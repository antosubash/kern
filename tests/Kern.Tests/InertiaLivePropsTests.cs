using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Kern.Inertia;
using Kern.Jobs.Worker;
using Kern.Playground.Models;
using Kern.Realtime;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using InertiaApi = Kern.Inertia.Inertia;

namespace Kern.Tests;

public sealed class InertiaLivePropsTests
{
    private const string _inertiaHeader = "X-Inertia";
    private const string _partialComponentHeader = "X-Inertia-Partial-Component";
    private const string _partialDataHeader = "X-Inertia-Partial-Data";
    private const string _tooLongChannel =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" +
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" +
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" +
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" +
        "a";
    private const string _tooLongHubPath = "/" + _tooLongChannel;

    private static readonly Uri _hubUri = new("http://localhost/_kern/realtime");
    private static readonly TimeSpan _eventTimeout = TimeSpan.FromSeconds(5);
    private static readonly string[] _expectedTasksProps = ["tasks", "stats"];
    private static readonly string[] _expectedAlertsProps = ["alerts"];
    private static readonly string[] _expectedChainedProps = ["chained"];

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Tasks")]
    [InlineData("tasks::1")]
    [InlineData("tasks:")]
    [InlineData("tasks\n")]
    [InlineData("1tasks")]
    [InlineData(_tooLongChannel)]
    public void LiveModifier_RejectsInvalidChannels(string channel)
    {
        Assert.Throws<ArgumentException>(() =>
        {
            _ = InertiaApi.Always("value").Live(channel);
        });
    }

    [Fact]
    public void LiveModifier_RejectsEmptyChannelArray()
    {
        Assert.Throws<ArgumentException>(static () =>
        {
            _ = InertiaApi.Always("value").Live([]);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/")]
    [InlineData("realtime")]
    [InlineData("/kern realtime")]
    [InlineData("/kern?a=1")]
    [InlineData("/kern#frag")]
    [InlineData(_tooLongHubPath)]
    public void InertiaOptions_RejectsInvalidRealtimeHubPath(string? hubPath)
    {
        ServiceCollection services = new();
        Assert.Throws<ArgumentException>(() =>
        {
            _ = services.AddKernInertia(options => options.RealtimeHubPath = hubPath!);
        });
    }

    [Fact]
    public async Task LiveProps_EmitsKernLiveMetadataIncludingDeferredAndPartialReloads()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartTestAppAsync(
            static endpoints =>
            {
                endpoints.MapGet("/live", static () => InertiaApi.Render(
                    "LivePage",
                    new InertiaProps
                    {
                        ["tasks"] = InertiaApi.Always("a").Live("tasks"),
                        ["stats"] = InertiaApi.Defer(static () => "b").Live("tasks"),
                        ["alerts"] = InertiaApi.Live("notifications", "c"),
                        ["chained"] = InertiaApi.Always("d").Live("a").Live("b").Live("a"),
                    }));

                endpoints.MapGet("/plain", static () => InertiaApi.Render(
                    "PlainPage",
                    new InertiaProps
                    {
                        ["message"] = "no live props",
                    }));
            },
            cancellationToken);

        HttpClient client = app.GetTestClient();

        using (HttpRequestMessage initialRequest = CreateInertiaRequest("/live"))
        using (HttpResponseMessage initialResponse = await client.SendAsync(initialRequest, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
            using JsonDocument doc = await ReadJsonAsync(initialResponse, cancellationToken);
            JsonElement props = doc.RootElement.GetProperty("props");

            Assert.Equal("a", props.GetProperty("tasks").GetString());
            Assert.False(props.TryGetProperty("stats", out _));
            Assert.Equal("c", props.GetProperty("alerts").GetString());
            Assert.Equal("d", props.GetProperty("chained").GetString());

            AssertLiveMetadata(props);
        }

        using (HttpRequestMessage partialRequest = CreateInertiaRequest("/live"))
        {
            partialRequest.Headers.Add(_partialComponentHeader, "LivePage");
            partialRequest.Headers.Add(_partialDataHeader, "stats");
            using HttpResponseMessage partialResponse = await client.SendAsync(partialRequest, cancellationToken);

            Assert.Equal(HttpStatusCode.OK, partialResponse.StatusCode);
            using JsonDocument doc = await ReadJsonAsync(partialResponse, cancellationToken);
            JsonElement props = doc.RootElement.GetProperty("props");

            Assert.Equal("b", props.GetProperty("stats").GetString());
            Assert.False(props.TryGetProperty("alerts", out _));

            AssertLiveMetadata(props);
        }

        using (HttpRequestMessage plainRequest = CreateInertiaRequest("/plain"))
        using (HttpResponseMessage plainResponse = await client.SendAsync(plainRequest, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, plainResponse.StatusCode);
            using JsonDocument doc = await ReadJsonAsync(plainResponse, cancellationToken);
            JsonElement props = doc.RootElement.GetProperty("props");

            Assert.Equal("no live props", props.GetProperty("message").GetString());
            Assert.False(props.TryGetProperty("_kernLive", out _));
        }

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Playground_LiveTasks_BroadcastsOnTaskCreationAndWorkflowApproval()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        using (HttpRequestMessage tasksRequest = CreateInertiaRequest("/tasks"))
        using (HttpResponseMessage tasksResponse = await client.SendAsync(tasksRequest, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, tasksResponse.StatusCode);
            using JsonDocument tasksDoc = await ReadJsonAsync(tasksResponse, cancellationToken);
            JsonElement kernLive = tasksDoc.RootElement.GetProperty("props").GetProperty("_kernLive");

            Assert.Equal("/_kern/realtime", kernLive.GetProperty("hubUrl").GetString());
            string[] tasksProps = ReadStringArray(kernLive.GetProperty("channels").GetProperty("tasks"));
            Assert.Contains("tasks", tasksProps);
            Assert.Contains("stats", tasksProps);
            Assert.Contains("summary", tasksProps);
        }

        await using HubConnection connection = new HubConnectionBuilder()
            .WithUrl(_hubUri, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            })
            .Build();

        Channel<RealtimeClientEvent> received = CreateEventChannel();
        using IDisposable handler = connection.On<RealtimeClientEvent>(
            KernRealtimeHub.ClientEventMethod,
            evt => received.Writer.TryWrite(evt));

        await connection.StartAsync(cancellationToken);
        await connection.InvokeAsync("Subscribe", "tasks", cancellationToken);

        string uniqueTitle = $"Live task {Guid.NewGuid():N}"[..24];
        using HttpResponseMessage createTaskResponse = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new CreateTaskRequest { Title = uniqueTitle, Notes = "Live props test" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.Created, createTaskResponse.StatusCode);
        TaskItem? createdTask = await createTaskResponse.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
        Assert.NotNull(createdTask);

        RealtimeClientEvent createdEvent = await ReadEventAsync(received.Reader, _eventTimeout, cancellationToken);
        AssertInvalidateTasksEvent(createdEvent);

        using HttpResponseMessage startResponse = await client.PostAsync(
            new Uri($"/api/tasks/{createdTask.Id}/approval", UriKind.Relative),
            content: null,
            cancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, startResponse.StatusCode);
        using JsonDocument startDoc = await ReadJsonAsync(startResponse, cancellationToken);
        Guid runId = startDoc.RootElement.GetProperty("runId").GetGuid();

        KernQueueWorker worker = factory.Services.GetRequiredService<KernQueueWorker>();
        Assert.True(await DrainQueueAsync(worker, cancellationToken) >= 1);

        using HttpResponseMessage waitingResponse = await client.GetAsync(
            new Uri($"/api/workflows/{runId}", UriKind.Relative),
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, waitingResponse.StatusCode);
        using JsonDocument waitingDoc = await ReadJsonAsync(waitingResponse, cancellationToken);
        string tokenId = waitingDoc.RootElement
            .GetProperty("tokens")
            .EnumerateArray()
            .Single()
            .GetProperty("tokenId")
            .GetString()!;

        using HttpResponseMessage resolveResponse = await client.PostAsJsonAsync(
            new Uri($"/api/workflows/tokens/{tokenId}", UriKind.Relative),
            new { approved = true, note = "ship it" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, resolveResponse.StatusCode);
        Assert.True(await DrainQueueAsync(worker, cancellationToken) >= 1);

        RealtimeClientEvent approvalEvent = await ReadEventAsync(received.Reader, _eventTimeout, cancellationToken);
        AssertInvalidateTasksEvent(approvalEvent);

        await connection.StopAsync(cancellationToken);
    }

    private static void AssertLiveMetadata(JsonElement props)
    {
        JsonElement kernLive = props.GetProperty("_kernLive");
        Assert.Equal("/_kern/realtime", kernLive.GetProperty("hubUrl").GetString());

        JsonElement channels = kernLive.GetProperty("channels");
        Assert.Equal(4, channels.EnumerateObject().Count());
        Assert.Equal(_expectedTasksProps, ReadStringArray(channels.GetProperty("tasks")));
        Assert.Equal(_expectedAlertsProps, ReadStringArray(channels.GetProperty("notifications")));
        Assert.Equal(_expectedChainedProps, ReadStringArray(channels.GetProperty("a")));
        Assert.Equal(_expectedChainedProps, ReadStringArray(channels.GetProperty("b")));
    }

    private static void AssertInvalidateTasksEvent(RealtimeClientEvent evt)
    {
        Assert.Equal("tasks", evt.Channel);
        Assert.Equal("invalidate", evt.Event);
        Assert.Null(evt.Payload);
    }

    private static string[] ReadStringArray(JsonElement element) =>
        [.. element.EnumerateArray().Select(static item => item.GetString()!)];

    private static async Task<WebApplication> StartTestAppAsync(
        Action<WebApplication> mapEndpoints,
        CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddKernInertia(static options =>
        {
            options.UseVite = false;
            options.HeadTags = static _ => "";
            options.Version = static _ => "v1";
        });

        WebApplication app = builder.Build();
        app.UseKernInertia();
        mapEndpoints(app);

        await app.StartAsync(cancellationToken);
        return app;
    }

    private static HttpRequestMessage CreateInertiaRequest(string path)
    {
        HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add(_inertiaHeader, "true");
        return request;
    }

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonDocument.Parse(body);
    }

    private static Channel<RealtimeClientEvent> CreateEventChannel() =>
        Channel.CreateUnbounded<RealtimeClientEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

    private static async Task<RealtimeClientEvent> ReadEventAsync(
        ChannelReader<RealtimeClientEvent> reader,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        return await reader.ReadAsync(timeoutCts.Token);
    }

    private static async Task<int> DrainQueueAsync(
        KernQueueWorker worker,
        CancellationToken cancellationToken)
    {
        int processed = 0;
        while (true)
        {
            int count = await worker.ProcessOnceAsync(cancellationToken: cancellationToken);
            if (count == 0)
            {
                return processed;
            }

            processed += count;
        }
    }
}
