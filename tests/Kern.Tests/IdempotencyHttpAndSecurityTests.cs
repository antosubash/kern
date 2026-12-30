using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Core.Idempotency;
using Kern.Core.Idempotency.Commands;
using Kern.Data.Idempotency;
using Kern.Playground.Bootstrap;
using Kern.Redis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class IdempotencyHttpAndSecurityTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReplayAndPayloadMismatchAndPartitionIsolation_WorkAsSpecified()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int executions = 0;

        await using WebApplication app = await StartAppAsync(
            configureRoutes: api =>
            {
                api.MapPost(
                    "/orders",
                    async (HttpContext httpContext, OrderPayload payload) =>
                    {
                        int number = Interlocked.Increment(ref executions);
                        httpContext.Response.Headers.Location = $"/api/orders/{number}";
                        httpContext.Response.Headers.ETag = $"\"v{number}\"";
                        httpContext.Response.Headers["X-Request-Id"] = $"req-{number}";
                        return TypedResults.Created($"/api/orders/{number}", new { id = number, item = payload.Item });
                    })
                    .RequireIdempotency();

                api.MapPost(
                    "/invoices",
                    (OrderPayload payload) =>
                    {
                        int number = Interlocked.Increment(ref executions);
                        return TypedResults.Created($"/api/invoices/{number}", new { id = number, item = payload.Item });
                    })
                    .RequireIdempotency();
            },
            configureOptions: null,
            ct);

        using HttpClient client = app.GetTestClient();

        // Missing header when required=false passes straight through.
        using HttpResponseMessage noKeyResp = await client.PostAsJsonAsync("/api/orders", new OrderPayload("book"), ct);
        Assert.Equal(HttpStatusCode.Created, noKeyResp.StatusCode);
        Assert.False(noKeyResp.Headers.Contains(IdempotencyDefaults.ReplayedHeaderName));
        Assert.Equal(1, executions);

        // First keyed request executes and stores response.
        using HttpResponseMessage first = await SendJsonAsync(client, HttpMethod.Post, "/api/orders", """{"item":"lamp"}""", "order-key-1", ct: ct);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.False(first.Headers.Contains(IdempotencyDefaults.ReplayedHeaderName));
        string firstBody = await first.Content.ReadAsStringAsync(ct);
        Assert.Equal(2, executions);

        // Exact duplicate replays response with Idempotency-Replayed: true and safe headers.
        using HttpResponseMessage replay = await SendJsonAsync(client, HttpMethod.Post, "/api/orders", """{"item":"lamp"}""", "order-key-1", ct: ct);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues(IdempotencyDefaults.ReplayedHeaderName).Single());
        Assert.Equal("/api/orders/2", replay.Headers.Location?.OriginalString);
        Assert.Equal("\"v2\"", replay.Headers.ETag?.Tag);
        Assert.Equal("req-2", replay.Headers.GetValues("X-Request-Id").Single());
        Assert.Equal(firstBody, await replay.Content.ReadAsStringAsync(ct));
        Assert.Equal(2, executions);

        // Same key with different payload returns 422 ProblemDetails.
        using HttpResponseMessage mismatch = await SendJsonAsync(client, HttpMethod.Post, "/api/orders", """{"item":"chair"}""", "order-key-1", ct: ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);
        Assert.Contains("application/problem+json", mismatch.Content.Headers.ContentType?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, executions);

        // Same key with different route/path is partitioned separately.
        using HttpResponseMessage otherRoute = await SendJsonAsync(client, HttpMethod.Post, "/api/invoices", """{"item":"lamp"}""", "order-key-1", ct: ct);
        Assert.Equal(HttpStatusCode.Created, otherRoute.StatusCode);
        Assert.Equal(3, executions);

        // Same key with different authenticated user is partitioned separately.
        using HttpResponseMessage userA = await SendJsonAsync(client, HttpMethod.Post, "/api/orders", """{"item":"lamp"}""", "shared-user-key", userId: "alice", ct: ct);
        using HttpResponseMessage userB = await SendJsonAsync(client, HttpMethod.Post, "/api/orders", """{"item":"lamp"}""", "shared-user-key", userId: "bob", ct: ct);
        Assert.Equal(HttpStatusCode.Created, userA.StatusCode);
        Assert.Equal(HttpStatusCode.Created, userB.StatusCode);
        Assert.Equal(5, executions);
    }

    [Fact]
    public async Task ConcurrentDuplicateRequests_ExecuteOnceAndReturnConflictThenReplay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int executions = 0;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using WebApplication app = await StartAppAsync(
            configureRoutes: api =>
            {
                api.MapPost(
                    "/slow",
                    async (OrderPayload payload, CancellationToken requestCt) =>
                    {
                        int count = Interlocked.Increment(ref executions);
                        entered.TrySetResult();
                        await release.Task.WaitAsync(requestCt);
                        return TypedResults.Created($"/api/slow/{count}", new { id = count, payload.Item });
                    })
                    .RequireIdempotency(required: true);
            },
            configureOptions: null,
            ct);

        using HttpClient client = app.GetTestClient();

        Task<HttpResponseMessage> firstTask = Task.Run(
            async () =>
            {
                using HttpClient firstClient = app.GetTestClient();
                return await SendJsonAsync(firstClient, HttpMethod.Post, "/api/slow", """{"item":"widget"}""", "concurrent-1", ct: ct);
            },
            ct);

        HttpResponseMessage? first = null;
        try
        {
            await entered.Task.WaitAsync(ct);

            using HttpResponseMessage conflict = await SendJsonAsync(client, HttpMethod.Post, "/api/slow", """{"item":"widget"}""", "concurrent-1", ct: ct);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Contains("application/problem+json", conflict.Content.Headers.ContentType?.ToString(), StringComparison.OrdinalIgnoreCase);

            using HttpResponseMessage inFlightMismatch = await SendJsonAsync(client, HttpMethod.Post, "/api/slow", """{"item":"other"}""", "concurrent-1", ct: ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, inFlightMismatch.StatusCode);
        }
        finally
        {
            release.TrySetResult();
            first = await firstTask;
        }

        using (first)
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        Assert.Equal(1, executions);

        using HttpResponseMessage replay = await SendJsonAsync(client, HttpMethod.Post, "/api/slow", """{"item":"widget"}""", "concurrent-1", ct: ct);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues(IdempotencyDefaults.ReplayedHeaderName).Single());
        Assert.Equal(1, executions);
    }

    [Fact]
    public async Task RequiredModeAndBadInputs_RejectCleanlyWithoutEchoingRawKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int executions = 0;

        await using WebApplication app = await StartAppAsync(
            configureRoutes: api =>
            {
                api.MapPost(
                    "/strict",
                    (OrderPayload payload) =>
                    {
                        Interlocked.Increment(ref executions);
                        return TypedResults.Ok(payload);
                    })
                    .RequireIdempotency(required: true);
            },
            configureOptions: options =>
            {
                options.MaxKeyLength = 32;
                options.MaxRequestBodyBytes = 64;
            },
            ct);

        using HttpClient client = app.GetTestClient();

        // Missing header when required=true -> 400.
        using HttpResponseMessage missing = await client.PostAsJsonAsync("/api/strict", new OrderPayload("a"), ct);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(0, executions);

        // Blank, whitespace, disallowed charset, too long -> 400 without echoing raw key.
        string[] invalidKeys = ["", "   ", "bad key with spaces", "bad$key!", new('k', 33), "nonascii-é"];
        foreach (string invalidKey in invalidKeys)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, "/api/strict")
            {
                Content = new StringContent("""{"item":"a"}""", Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation(IdempotencyDefaults.HeaderName, invalidKey);
            using HttpResponseMessage response = await client.SendAsync(request, ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            string problemBody = await response.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(invalidKey))
            {
                Assert.DoesNotContain(invalidKey, problemBody, StringComparison.Ordinal);
            }
        }

        // Multiple header values -> 400.
        using HttpRequestMessage multiHeader = new(HttpMethod.Post, "/api/strict")
        {
            Content = new StringContent("""{"item":"a"}""", Encoding.UTF8, "application/json"),
        };
        multiHeader.Headers.TryAddWithoutValidation(IdempotencyDefaults.HeaderName, ["key-a", "key-b"]);
        using HttpResponseMessage multiResp = await client.SendAsync(multiHeader, ct);
        Assert.Equal(HttpStatusCode.BadRequest, multiResp.StatusCode);

        // Oversized request body -> 413 Payload Too Large.
        string largeJson = $$"""{"item":"{{new string('x', 100)}}"}""";
        using HttpResponseMessage tooLarge = await SendJsonAsync(client, HttpMethod.Post, "/api/strict", largeJson, "valid-key-1", ct: ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal(0, executions);
    }

    [Fact]
    public async Task OversizedResponseAndTransientErrors_ReleaseClaimAndStreamCompleteResponse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int largeCalls = 0;
        int flakyCalls = 0;

        await using WebApplication app = await StartAppAsync(
            configureRoutes: api =>
            {
                api.MapPost(
                    "/large",
                    () =>
                    {
                        int n = Interlocked.Increment(ref largeCalls);
                        return Results.Text($"{n}:{new string('z', 200)}");
                    })
                    .RequireIdempotency();

                api.MapPost(
                    "/flaky",
                    () =>
                    {
                        int n = Interlocked.Increment(ref flakyCalls);
                        return n == 1
                            ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                            : Results.Ok(new { attempt = n });
                    })
                    .RequireIdempotency();
            },
            configureOptions: options => options.MaxResponseBytes = 64,
            ct);

        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage large1 = await SendJsonAsync(client, HttpMethod.Post, "/api/large", "{}", "large-key", ct: ct);
        string body1 = await large1.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.OK, large1.StatusCode);
        Assert.StartsWith("1:", body1, StringComparison.Ordinal);
        Assert.Equal(202, body1.Length);

        // Oversized response released the claim, so second call executes fresh.
        using HttpResponseMessage large2 = await SendJsonAsync(client, HttpMethod.Post, "/api/large", "{}", "large-key", ct: ct);
        string body2 = await large2.Content.ReadAsStringAsync(ct);
        Assert.StartsWith("2:", body2, StringComparison.Ordinal);
        Assert.Equal(2, largeCalls);

        // 503 releases the claim so retry succeeds and caches 200.
        using HttpResponseMessage flaky1 = await SendJsonAsync(client, HttpMethod.Post, "/api/flaky", "{}", "flaky-key", ct: ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, flaky1.StatusCode);

        using HttpResponseMessage flaky2 = await SendJsonAsync(client, HttpMethod.Post, "/api/flaky", "{}", "flaky-key", ct: ct);
        Assert.Equal(HttpStatusCode.OK, flaky2.StatusCode);
        Assert.False(flaky2.Headers.Contains(IdempotencyDefaults.ReplayedHeaderName));

        using HttpResponseMessage flaky3 = await SendJsonAsync(client, HttpMethod.Post, "/api/flaky", "{}", "flaky-key", ct: ct);
        Assert.Equal(HttpStatusCode.OK, flaky3.StatusCode);
        Assert.Equal("true", flaky3.Headers.GetValues(IdempotencyDefaults.ReplayedHeaderName).Single());
        Assert.Equal(2, flakyCalls);
    }

    [Fact]
    public async Task SecurityAndTelemetry_NeverStoreSensitiveHeadersOrEmitRawKeys()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string rawSecretKey = "sensitive-client-key-987654";

        List<Activity> activities = [];
        List<KeyValuePair<string, object?>> metricTags = [];

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => string.Equals(source.Name, KernDiagnostics.IdempotencyName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, KernDiagnostics.IdempotencyName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            lock (metricTags)
            {
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    metricTags.Add(tag);
                }
            }
        });
        meterListener.Start();

        await using WebApplication app = await StartAppAsync(
            configureRoutes: api =>
            {
                api.MapPost(
                    "/secure",
                    (HttpContext httpContext) =>
                    {
                        httpContext.Response.Headers.Append("Set-Cookie", "sid=secret-cookie-value");
                        httpContext.Response.Headers.Append("Authorization", "Bearer secret-auth-value");
                        httpContext.Response.Headers.Append("X-Api-Key", "secret-api-key-value");
                        httpContext.Response.Headers.Append("X-Request-Id", "safe-req-id");
                        return TypedResults.Ok(new { ok = true });
                    })
                    .RequireIdempotency();
            },
            configureOptions: options =>
            {
                // Even if misconfigured into AllowedResponseHeaders, forbidden secret headers must never persist or replay.
                options.AllowedResponseHeaders.Add("Set-Cookie");
                options.AllowedResponseHeaders.Add("Authorization");
                options.AllowedResponseHeaders.Add("X-Api-Key");
            },
            ct);

        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage first = await SendJsonAsync(client, HttpMethod.Post, "/api/secure", "{}", rawSecretKey, ct: ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(first.Headers.Contains("Set-Cookie"));

        using HttpResponseMessage replay = await SendJsonAsync(client, HttpMethod.Post, "/api/secure", "{}", rawSecretKey, ct: ct);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues(IdempotencyDefaults.ReplayedHeaderName).Single());
        Assert.False(replay.Headers.Contains("Set-Cookie"));
        Assert.False(replay.Headers.Contains("Authorization"));
        Assert.False(replay.Headers.Contains("X-Api-Key"));
        Assert.Equal("safe-req-id", replay.Headers.GetValues("X-Request-Id").Single());

        string expectedTelemetryHash = KernIdempotencyValidation.ComputeTelemetryHash(rawSecretKey);
        lock (activities)
        {
            Assert.NotEmpty(activities);
            foreach (Activity activity in activities)
            {
                foreach (KeyValuePair<string, string?> tag in activity.Tags)
                {
                    Assert.DoesNotContain(rawSecretKey, tag.Value ?? string.Empty, StringComparison.Ordinal);
                }
            }

            Assert.Contains(activities, a => string.Equals(a.GetTagItem("kern.idempotency.key_hash") as string, expectedTelemetryHash, StringComparison.Ordinal));
        }

        lock (metricTags)
        {
            Assert.NotEmpty(metricTags);
            foreach (KeyValuePair<string, object?> tag in metricTags)
            {
                Assert.DoesNotContain(rawSecretKey, tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal);
                Assert.NotEqual("kern.idempotency.key_hash", tag.Key);
            }
        }
    }

    [Fact]
    public async Task StartupValidationPruneCommandAndRedisOverride_WorkProperly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        KernIdempotencyOptions invalid = new()
        {
            HeaderName = "Bad Header!",
            ReplayedHeaderName = "Bad Header!",
            Ttl = TimeSpan.Zero,
            InFlightTimeout = TimeSpan.FromHours(1),
            MaxKeyLength = 0,
            MaxResponseBytes = 0,
            MaxRequestBodyBytes = 0,
            PostgresConnectionString = "   ",
        };
        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernIdempotencyDataValidator.Validate(invalid));
        Assert.True(ex.Errors.Count >= 6);

        FakeTimeProvider timeProvider = new(_fixedNow);
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services => services.AddSingleton<TimeProvider>(timeProvider),
        };
        options.Packages.Add(new KernIdempotencyPackage());
        await using WebApplication app = KernApp.Build([], options);
        IIdempotencyStore store = app.Services.GetRequiredService<IIdempotencyStore>();

        string scopeHash = KernIdempotencyValidation.ComputeScopeHash("prune-1", "anon", "POST", "/api/x");
        string requestHash = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/x", "", "application/json", [1]);
        Guid owner = Guid.NewGuid();
        _ = await store.TryClaimAsync(scopeHash, requestHash, owner, TimeSpan.FromSeconds(10), ct);
        timeProvider.Advance(TimeSpan.FromSeconds(20));

        TestConsole console = new();
        IdempotencyPruneCommand command = new();
        int badExit = await command.ExecuteAsync(
            new KernCommandContext(app, ["--unknown"], console, [command], timeProvider, options),
            ct);
        Assert.Equal(1, badExit);
        Assert.Contains("Unknown option", console.Output, StringComparison.Ordinal);

        int okExit = await command.ExecuteAsync(
            new KernCommandContext(app, [], console, [command], timeProvider, options),
            ct);
        Assert.Equal(0, okExit);
        Assert.Contains("Pruned 1 expired idempotency record(s)", console.Output, StringComparison.Ordinal);

        string? redisUrl = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
        if (!string.IsNullOrWhiteSpace(redisUrl))
        {
            KernOptions redisOptions = new()
            {
                EnableStaticAssets = false,
                ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            };
            redisOptions.Packages.Add(new KernRedisPackage(redis =>
            {
                redis.ConnectionString = redisUrl;
                redis.UseIdempotency = true;
            }));
            redisOptions.Packages.Add(new KernIdempotencyPackage());

            await using WebApplication redisApp = KernApp.Build([], redisOptions);
            Assert.Equal("redis", redisApp.Services.GetRequiredService<IIdempotencyStore>().DriverName);
        }
    }

    [Fact]
    public async Task PlaygroundPostApiTasks_SupportsOptionalIdempotencyReplayAndMismatch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create();
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static builder => builder.WebHost.UseTestServer();

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        // Omitting header still works for existing callers.
        using HttpResponseMessage withoutKey = await SendJsonAsync(
            client,
            HttpMethod.Post,
            "/api/tasks",
            """{"title":"No Key Task","notes":""}""",
            idempotencyKey: null,
            ct: ct);
        Assert.Equal(HttpStatusCode.Created, withoutKey.StatusCode);

        // Sending Idempotency-Key replays the exact created task.
        using HttpResponseMessage first = await SendJsonAsync(
            client,
            HttpMethod.Post,
            "/api/tasks",
            """{"title":"Idempotent Task","notes":"once"}""",
            idempotencyKey: "playground-task-001",
            ct: ct);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using JsonDocument doc1 = JsonDocument.Parse(await first.Content.ReadAsStringAsync(ct));
        int createdId = doc1.RootElement.GetProperty("id").GetInt32();

        using HttpResponseMessage replay = await SendJsonAsync(
            client,
            HttpMethod.Post,
            "/api/tasks",
            """{"title":"Idempotent Task","notes":"once"}""",
            idempotencyKey: "playground-task-001",
            ct: ct);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues(IdempotencyDefaults.ReplayedHeaderName).Single());
        using JsonDocument doc2 = JsonDocument.Parse(await replay.Content.ReadAsStringAsync(ct));
        Assert.Equal(createdId, doc2.RootElement.GetProperty("id").GetInt32());

        // Reusing key with a different payload returns 422.
        using HttpResponseMessage mismatch = await SendJsonAsync(
            client,
            HttpMethod.Post,
            "/api/tasks",
            """{"title":"Different Task","notes":"once"}""",
            idempotencyKey: "playground-task-001",
            ct: ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);

        await app.StopAsync(ct);
    }

    private static async Task<WebApplication> StartAppAsync(
        Action<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder> configureRoutes,
        Action<KernIdempotencyOptions>? configureOptions,
        CancellationToken ct)
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureMiddleware = static app =>
            {
                app.Use(static (httpContext, next) =>
                {
                    if (httpContext.Request.Headers.TryGetValue("X-Test-User", out Microsoft.Extensions.Primitives.StringValues userId) &&
                        userId.Count > 0)
                    {
                        ClaimsIdentity identity = new(
                            [new Claim(ClaimTypes.NameIdentifier, userId[0]!)],
                            authenticationType: "Test");
                        httpContext.User = new ClaimsPrincipal(identity);
                    }

                    return next(httpContext);
                });
            },
        };
        options.Packages.Add(new KernIdempotencyPackage(configureOptions));
        options.Routes.Api = configureRoutes;

        WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        return app;
    }

    private static async Task<HttpResponseMessage> SendJsonAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string json,
        string? idempotencyKey,
        string? userId = null,
        CancellationToken ct = default)
    {
        using HttpRequestMessage request = new(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        if (idempotencyKey is not null)
        {
            request.Headers.Add(IdempotencyDefaults.HeaderName, idempotencyKey);
        }

        if (userId is not null)
        {
            request.Headers.Add("X-Test-User", userId);
        }

        return await client.SendAsync(request, ct);
    }
}

internal sealed record OrderPayload(string Item);
