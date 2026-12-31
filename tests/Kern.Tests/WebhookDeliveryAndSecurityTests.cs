using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kern.Core.Diagnostics;
using Kern.Core.Webhooks;
using Kern.Data.Outbox;
using Kern.Jobs;
using Kern.Jobs.Webhooks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class WebhookDeliveryAndSecurityTests
{
    private const string _endpointSecret = "whsec_delivery_test_secret_abcde";
    private const string _payloadSecretMarker = "sensitive-payload-marker-999";
    private static readonly string[] _taskCompletedEvents = ["task.completed"];
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task DispatcherAndHandler_SignsPayloadOmitsSecretFromJobAndRedactsTelemetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryWebhookStore store = new(timeProvider, new EphemeralDataProtectionProvider());
        RecordingQueue queue = new();
        KernWebhookOptions options = new()
        {
            InitialBackoff = TimeSpan.FromSeconds(10),
            MaxBackoff = TimeSpan.FromMinutes(5),
            AutoDisableThreshold = 3,
        };

        WebhookEndpointRecord endpoint = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration(
                "https://hooks.example.com/receive?token=query-secret-xyz",
                _endpointSecret,
                ["task.completed"]),
            ct);

        ConcurrentQueue<string> observedValues = new();
        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static src => string.Equals(src.Name, KernDiagnostics.WebhooksName, StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
                {
                    observedValues.Enqueue($"{tag.Key}={tag.Value}");
                }
            },
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, KernDiagnostics.WebhooksName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                observedValues.Enqueue($"{tag.Key}={tag.Value}");
            }
        });
        meterListener.Start();

        KernWebhookDispatcher dispatcher = new(store, queue, options);
        WebhookDispatchResult dispatched = await dispatcher.DispatchAsync(
            "task.completed",
            new { taskId = 42, note = _payloadSecretMarker },
            dedupKey: "task-42",
            cancellationToken: ct);

        Assert.Equal(1, dispatched.MatchedEndpoints);
        Assert.Single(dispatched.DeliveryIds);
        QueuedCall queued = Assert.Single(queue.Calls);
        WebhookDeliveryJob job = Assert.IsType<WebhookDeliveryJob>(queued.Job);

        // Rule 14: signing secret never enters queue job payload or ToString().
        Assert.DoesNotContain(_endpointSecret, JsonSerializer.Serialize(job), StringComparison.Ordinal);
        Assert.DoesNotContain(_endpointSecret, job.ToString(), StringComparison.Ordinal);

        HttpRequestMessage? capturedRequest = null;
        byte[]? capturedBody = null;
        using StubHttpClientFactory httpFactory = new(async (req, token) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsByteArrayAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("response-body-pii-should-never-log"),
            };
        });

        WebhookDeliveryJobHandler handler = new(
            store,
            httpFactory,
            queue,
            options,
            timeProvider,
            NullLogger<WebhookDeliveryJobHandler>.Instance);

        await handler.HandleAsync(job, ct);

        Assert.NotNull(capturedRequest);
        Assert.NotNull(capturedBody);
        string sigHeader = capturedRequest.Headers.GetValues(WebhookDefaults.SignatureHeaderName).Single();
        Assert.True(WebhookSignature.TryParseTimestampedHeader(sigHeader, out long ts, out IReadOnlyList<string> sigs, out _));
        Assert.Equal(_fixedNow.ToUnixTimeSeconds(), ts);
        Assert.True(WebhookSignature.VerifyAny([_endpointSecret], ts, capturedBody, sigs, out _));
        Assert.Equal("task.completed", capturedRequest.Headers.GetValues(WebhookDefaults.EventHeaderName).Single());

        WebhookDeliveryRecord? delivery = await store.GetDeliveryAsync(job.DeliveryId, ct);
        Assert.NotNull(delivery);
        Assert.Equal(WebhookDeliveryStatus.Delivered, delivery.Status);
        Assert.Equal(200, delivery.LastStatusCode);
        Assert.DoesNotContain(_payloadSecretMarker, delivery.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("response-body-pii", delivery.ToString(), StringComparison.Ordinal);

        // Rule 14: traces and metrics must never contain secret, query string, or payload content.
        foreach (string observed in observedValues)
        {
            Assert.DoesNotContain(_endpointSecret, observed, StringComparison.Ordinal);
            Assert.DoesNotContain("query-secret-xyz", observed, StringComparison.Ordinal);
            Assert.DoesNotContain(_payloadSecretMarker, observed, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Handler_RetriesWithExponentialBackoffAndAutoDisables()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryWebhookStore store = new(timeProvider, new EphemeralDataProtectionProvider());
        RecordingQueue queue = new();
        KernWebhookOptions options = new()
        {
            MaxAttempts = 4,
            InitialBackoff = TimeSpan.FromSeconds(10),
            MaxBackoff = TimeSpan.FromSeconds(30),
            AutoDisableThreshold = 3,
        };

        WebhookEndpointRecord endpoint = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/fail", _endpointSecret, ["task.completed"]),
            ct);
        Guid deliveryId = Guid.CreateVersion7();
        _ = await store.CreateDeliveryAsync(new WebhookDeliveryWorkItem(deliveryId, endpoint.Id, "task.completed", 4), ct);

        using StubHttpClientFactory httpFactory = new((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("raw-error-body-must-not-be-stored"),
            }));

        WebhookDeliveryJobHandler handler = new(
            store,
            httpFactory,
            queue,
            options,
            timeProvider,
            NullLogger<WebhookDeliveryJobHandler>.Instance);

        WebhookDeliveryJob attempt1 = new(deliveryId, endpoint.Id, "task.completed", """{"ok":false}""", Attempt: 1, MaxAttempts: 4);
        await handler.HandleAsync(attempt1, ct);
        Assert.Single(queue.Calls);
        Assert.Equal(TimeSpan.FromSeconds(10), queue.Calls[0].Options?.Delay);

        WebhookDeliveryJob attempt2 = (WebhookDeliveryJob)queue.Calls[0].Job;
        Assert.Equal(2, attempt2.Attempt);
        await handler.HandleAsync(attempt2, ct);
        Assert.Equal(2, queue.Calls.Count);
        Assert.Equal(TimeSpan.FromSeconds(20), queue.Calls[1].Options?.Delay);

        // Third consecutive failure hits AutoDisableThreshold = 3 and stops further retries.
        WebhookDeliveryJob attempt3 = (WebhookDeliveryJob)queue.Calls[1].Job;
        await handler.HandleAsync(attempt3, ct);
        Assert.Equal(2, queue.Calls.Count);

        WebhookEndpointRecord? disabled = await store.GetEndpointAsync(endpoint.Id, ct);
        Assert.NotNull(disabled);
        Assert.False(disabled.Enabled);

        WebhookDeliveryRecord? delivery = await store.GetDeliveryAsync(deliveryId, ct);
        Assert.NotNull(delivery);
        Assert.Equal(WebhookDeliveryStatus.Disabled, delivery.Status);
        Assert.Equal("http_500", delivery.LastErrorType);
        Assert.DoesNotContain("raw-error-body", delivery.ToString(), StringComparison.Ordinal);

        // Subsequent delivery job skips HTTP call when endpoint is disabled.
        await handler.HandleAsync(attempt3, ct);
        Assert.Equal(3, httpFactory.CallCount);
    }

    [Fact]
    public async Task Handler_BlocksSsrfRedirectAndNonRetryable4xx()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryWebhookStore store = new(timeProvider, new EphemeralDataProtectionProvider());
        RecordingQueue queue = new();
        KernWebhookOptions options = new() { MaxAttempts = 3, AutoDisableThreshold = 5 };

        // 1. SSRF exception disables endpoint immediately.
        WebhookEndpointRecord ssrfEndpoint = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/ssrf", _endpointSecret, ["task.completed"]),
            ct);
        Guid ssrfDeliveryId = Guid.CreateVersion7();
        _ = await store.CreateDeliveryAsync(new WebhookDeliveryWorkItem(ssrfDeliveryId, ssrfEndpoint.Id, "task.completed", 3), ct);
        using StubHttpClientFactory ssrfFactory = new((_, _) =>
            throw new HttpRequestException("blocked", new WebhookSsrfException()));
        WebhookDeliveryJobHandler ssrfHandler = new(store, ssrfFactory, queue, options, timeProvider, NullLogger<WebhookDeliveryJobHandler>.Instance);
        await ssrfHandler.HandleAsync(new WebhookDeliveryJob(ssrfDeliveryId, ssrfEndpoint.Id, "task.completed", "{}", 1, 3), ct);

        Assert.Empty(queue.Calls);
        Assert.False((await store.GetEndpointAsync(ssrfEndpoint.Id, ct))!.Enabled);
        Assert.Equal("ssrf_blocked", (await store.GetDeliveryAsync(ssrfDeliveryId, ct))!.LastErrorType);

        // 2. 302 redirect is treated as blocked non-retryable failure.
        WebhookEndpointRecord redirectEndpoint = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/redir", _endpointSecret, ["task.completed"]),
            ct);
        Guid redirDeliveryId = Guid.CreateVersion7();
        _ = await store.CreateDeliveryAsync(new WebhookDeliveryWorkItem(redirDeliveryId, redirectEndpoint.Id, "task.completed", 3), ct);
        using StubHttpClientFactory redirFactory = new((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)));
        WebhookDeliveryJobHandler redirHandler = new(store, redirFactory, queue, options, timeProvider, NullLogger<WebhookDeliveryJobHandler>.Instance);
        await redirHandler.HandleAsync(new WebhookDeliveryJob(redirDeliveryId, redirectEndpoint.Id, "task.completed", "{}", 1, 3), ct);

        Assert.Empty(queue.Calls);
        WebhookDeliveryRecord? redirDelivery = await store.GetDeliveryAsync(redirDeliveryId, ct);
        Assert.Equal(WebhookDeliveryStatus.Failed, redirDelivery!.Status);
        Assert.Equal("redirect_blocked", redirDelivery.LastErrorType);

        // 3. 404 non-retryable fails terminally without scheduling retry.
        Guid notFoundDeliveryId = Guid.CreateVersion7();
        _ = await store.CreateDeliveryAsync(new WebhookDeliveryWorkItem(notFoundDeliveryId, redirectEndpoint.Id, "task.completed", 3), ct);
        using StubHttpClientFactory notFoundFactory = new((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        WebhookDeliveryJobHandler notFoundHandler = new(store, notFoundFactory, queue, options, timeProvider, NullLogger<WebhookDeliveryJobHandler>.Instance);
        await notFoundHandler.HandleAsync(new WebhookDeliveryJob(notFoundDeliveryId, redirectEndpoint.Id, "task.completed", "{}", 1, 3), ct);

        Assert.Empty(queue.Calls);
        Assert.Equal(WebhookDeliveryStatus.Failed, (await store.GetDeliveryAsync(notFoundDeliveryId, ct))!.Status);
    }

    [Fact]
    public async Task OutboxHandler_RejectsUnknownFieldsAndRelaysValidWebhook()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryWebhookStore store = new(timeProvider, new EphemeralDataProtectionProvider());
        RecordingQueue queue = new();
        KernWebhookDispatcher dispatcher = new(store, queue, new KernWebhookOptions());
        WebhookOutboxHandler outboxHandler = new(dispatcher);

        _ = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/outbox", _endpointSecret, ["task.completed"]),
            ct);

        // Unknown field rejected per Rule 11.
        await Assert.ThrowsAsync<JsonException>(() => outboxHandler.DispatchAsync(
            new OutboxMessage(1, "webhook", """{"eventType":"task.completed","payloadJson":"{}","unexpected":true}""", null, 1, 3, _fixedNow, _fixedNow, null, null, null),
            ct));

        // Valid outbox payload dispatches webhook job.
        await outboxHandler.DispatchAsync(
            new OutboxMessage(2, "webhook", """{"eventType":"task.completed","payloadJson":"{\"id\":99}"}""", null, 1, 3, _fixedNow, _fixedNow, null, null, null),
            ct);

        Assert.Single(queue.Calls);
    }

    [Fact]
    public async Task PlaygroundWebhookEndpoints_ValidateBadInputsRejectUnsignedAndAcceptSignedIncoming()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string testIncomingSecret = "whsec_playground_test_incoming_secret";
        FakeTimeProvider timeProvider = new(_fixedNow);

        await using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<TimeProvider>(timeProvider);
                    services.AddSingleton(new KernWebhookOptions()
                        .AddScheme("playground", static scheme =>
                        {
                            scheme.Secret = testIncomingSecret;
                            scheme.ReplayProtection = true;
                        }));
                });
            });
        using HttpClient client = factory.CreateClient();

        // Anonymous management route fails closed with 401.
        using HttpResponseMessage unauthList = await client.GetAsync(new Uri("/api/webhooks/endpoints", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthList.StatusCode);

        // Unsigned incoming webhook fails closed with 401.
        using HttpResponseMessage unsignedIncoming = await client.PostAsJsonAsync(
            new Uri("/api/webhooks/incoming", UriKind.Relative),
            new { eventType = "task.completed" },
            ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unsignedIncoming.StatusCode);

        // Valid signed incoming webhook succeeds and duplicate replay returns 409.
        const string incomingBody = """{"eventType":"task.completed","referenceId":"task-42"}""";
        long ts = _fixedNow.ToUnixTimeSeconds();
        string sig = WebhookSignature.ComputeSignatureHex(testIncomingSecret, ts, Encoding.UTF8.GetBytes(incomingBody));
        using (HttpRequestMessage signedReq = new(HttpMethod.Post, new Uri("/api/webhooks/incoming", UriKind.Relative))
        {
            Content = new StringContent(incomingBody, Encoding.UTF8, "application/json"),
        })
        {
            signedReq.Headers.TryAddWithoutValidation(WebhookDefaults.SignatureHeaderName, WebhookSignature.FormatTimestampedHeader(ts, sig));
            signedReq.Headers.TryAddWithoutValidation(WebhookDefaults.DeliveryIdHeaderName, "pg-deliv-1");
            using HttpResponseMessage signedOk = await client.SendAsync(signedReq, ct);
            Assert.Equal(HttpStatusCode.OK, signedOk.StatusCode);
        }

        using (HttpRequestMessage replayReq = new(HttpMethod.Post, new Uri("/api/webhooks/incoming", UriKind.Relative))
        {
            Content = new StringContent(incomingBody, Encoding.UTF8, "application/json"),
        })
        {
            replayReq.Headers.TryAddWithoutValidation(WebhookDefaults.SignatureHeaderName, WebhookSignature.FormatTimestampedHeader(ts, sig));
            replayReq.Headers.TryAddWithoutValidation(WebhookDefaults.DeliveryIdHeaderName, "pg-deliv-1");
            using HttpResponseMessage replayConflict = await client.SendAsync(replayReq, ct);
            Assert.Equal(HttpStatusCode.Conflict, replayConflict.StatusCode);
        }

        // Authenticate as demo user to test bad-input validation on POST /api/webhooks/endpoints.
        using HttpResponseMessage login = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email = Kern.Playground.Services.PlaygroundUserStore.DemoEmail, password = "kern-demo-pass" },
            ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        // Unknown JSON field rejected per Rule 11.
        using StringContent unknownField = new(
            """{"url":"https://hooks.example.com/ok","secret":"whsec_123","eventTypes":["task.completed"],"extra":true}""",
            Encoding.UTF8,
            "application/json");
        using HttpResponseMessage unknownResp = await client.PostAsync(new Uri("/api/webhooks/endpoints", UriKind.Relative), unknownField, ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknownResp.StatusCode);

        // Insecure http:// rejected by default.
        using HttpResponseMessage insecureResp = await client.PostAsJsonAsync(
            new Uri("/api/webhooks/endpoints", UriKind.Relative),
            new { url = "http://hooks.example.com/ok", secret = "whsec_123", eventTypes = _taskCompletedEvents },
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, insecureResp.StatusCode);

        // Valid endpoint creation omits secret from response!
        using HttpResponseMessage createdResp = await client.PostAsJsonAsync(
            new Uri("/api/webhooks/endpoints", UriKind.Relative),
            new { url = "https://hooks.example.com/ok?token=hide-me", secret = "whsec_never_return", eventTypes = _taskCompletedEvents },
            ct);
        Assert.Equal(HttpStatusCode.Created, createdResp.StatusCode);
        string createdBody = await createdResp.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("whsec_never_return", createdBody, StringComparison.Ordinal);
        Assert.DoesNotContain("hide-me", createdBody, StringComparison.Ordinal);

        // Creating and completing a task dispatches a task.completed webhook delivery record.
        using HttpResponseMessage createTaskResp = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Webhook completion task" },
            ct);
        Assert.Equal(HttpStatusCode.Created, createTaskResp.StatusCode);
        using JsonDocument createdTaskDoc = JsonDocument.Parse(await createTaskResp.Content.ReadAsStringAsync(ct));
        int taskId = createdTaskDoc.RootElement.GetProperty("id").GetInt32();

        using HttpResponseMessage completeTaskResp = await client.PatchAsJsonAsync(
            new Uri($"/api/tasks/{taskId}", UriKind.Relative),
            new { done = true },
            ct);
        Assert.Equal(HttpStatusCode.OK, completeTaskResp.StatusCode);

        using HttpResponseMessage deliveriesResp = await client.GetAsync(new Uri("/api/webhooks/deliveries", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, deliveriesResp.StatusCode);
        string deliveriesBody = await deliveriesResp.Content.ReadAsStringAsync(ct);
        Assert.Contains("task.completed", deliveriesBody, StringComparison.Ordinal);
        Assert.DoesNotContain("whsec_never_return", deliveriesBody, StringComparison.Ordinal);
    }

    private sealed record QueuedCall(IKernJob Job, KernDispatchOptions? Options);

    private sealed class RecordingQueue : IKernQueue
    {
        public List<QueuedCall> Calls { get; } = [];

        public Task<QueueEnqueueResult> DispatchAsync<TJob>(
            TJob job,
            KernDispatchOptions? options = null,
            CancellationToken cancellationToken = default)
            where TJob : IKernJob
        {
            Calls.Add(new QueuedCall(job, options));
            return Task.FromResult(new QueueEnqueueResult(Enqueued: true, JobId: Calls.Count));
        }

        public Task<int> DispatchBulkAsync<TJob>(
            IEnumerable<TJob> jobs,
            KernDispatchOptions? options = null,
            CancellationToken cancellationToken = default)
            where TJob : IKernJob
        {
            int count = 0;
            foreach (TJob job in jobs)
            {
                Calls.Add(new QueuedCall(job, options));
                count++;
            }

            return Task.FromResult(count);
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory, IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IHttpClientFactory _inner;
        private readonly StubHandler _handler;

        public StubHttpClientFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = new StubHandler(handler);
            ServiceCollection services = new();
            services.AddHttpClient(WebhookDefaults.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _handler);
            _provider = services.BuildServiceProvider();
            _inner = _provider.GetRequiredService<IHttpClientFactory>();
        }

        public int CallCount => _handler.CallCount;

        public HttpClient CreateClient(string name) => _inner.CreateClient(name);

        public void Dispose()
        {
            _provider.Dispose();
            _handler.Dispose();
        }
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        private int _calls;

        public int CallCount => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref _calls);
            return handler(request, cancellationToken);
        }
    }
}
