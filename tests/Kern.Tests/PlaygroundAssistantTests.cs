using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Kern.AI;
using Kern.Jobs.Worker;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Realtime;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class PlaygroundAssistantTests
{
    private const string _inertiaHeader = "X-Inertia";
    private const string _agentName = "playground.task-assistant";
    private static readonly Uri _hubUri = new("http://localhost/_kern/realtime");
    private static readonly TimeSpan _eventTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AssistantPage_RendersInertiaComponentWithToolsAndLiveTasks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpRequestMessage request = new(HttpMethod.Get, new Uri("/assistant", UriKind.Relative));
        request.Headers.Add(_inertiaHeader, "true");

        using HttpResponseMessage response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = await ReadJsonAsync(response, ct);
        Assert.Equal("Assistant", doc.RootElement.GetProperty("component").GetString());

        JsonElement props = doc.RootElement.GetProperty("props");
        Assert.Equal(_agentName, props.GetProperty("agentName").GetString());
        Assert.Equal("/_kern/realtime", props.GetProperty("realtimeHubPath").GetString());

        JsonElement tools = props.GetProperty("builtInTools");
        Assert.Equal(10, tools.GetArrayLength());
        Assert.Contains(
            tools.EnumerateArray(),
            static item => string.Equals(item.GetProperty("name").GetString(), "kern_list_routes", StringComparison.Ordinal));

        JsonElement liveChannels = props.GetProperty("_kernLive").GetProperty("channels");
        Assert.Contains(
            liveChannels.GetProperty("tasks").EnumerateArray(),
            static item => string.Equals(item.GetString(), "tasks", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"prompt":""}""")]
    [InlineData("""{"prompt":"   "}""")]
    [InlineData("""{"prompt":"list routes","unexpected":true}""")]
    public async Task StartAssistantRun_RejectsInvalidPayloads(string json)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        using StringContent content = new(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/assistant/runs", UriKind.Relative),
            content,
            ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task StartAssistantRun_RejectsPromptLongerThan500Characters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/assistant/runs", UriKind.Relative),
            new { prompt = new string('a', 501) },
            ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("list routes")]
    [InlineData("check queue status")]
    public async Task FrameworkInspectionPrompt_CompletesWithoutApproval(string prompt)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage startResponse = await client.PostAsJsonAsync(
            new Uri("/api/assistant/runs", UriKind.Relative),
            new { prompt },
            ct);

        Assert.Equal(HttpStatusCode.Accepted, startResponse.StatusCode);
        using JsonDocument startDoc = await ReadJsonAsync(startResponse, ct);
        Guid runId = startDoc.RootElement.GetProperty("runId").GetGuid();

        KernQueueWorker worker = factory.Services.GetRequiredService<KernQueueWorker>();
        Assert.True(await DrainQueueAsync(worker, ct) >= 1);

        using HttpResponseMessage statusResponse = await client.GetAsync(
            new Uri($"/api/workflows/{runId}", UriKind.Relative),
            ct);
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        using JsonDocument statusDoc = await ReadJsonAsync(statusResponse, ct);
        Assert.Equal("Completed", statusDoc.RootElement.GetProperty("run").GetProperty("status").GetString());
        Assert.Empty(statusDoc.RootElement.GetProperty("tokens").EnumerateArray());

        IAgentSessionStore sessionStore = factory.Services.GetRequiredService<IAgentSessionStore>();
        AgentSessionRecord? session = await sessionStore.GetAsync(runId.ToString("N"), ct);
        Assert.NotNull(session);
        Assert.Equal(_agentName, session.AgentName);
        Assert.Equal(1, session.Version);
    }

    [Fact]
    public async Task CompleteTaskPrompt_PausesForApproval_CompletesTaskAndBroadcastsInvalidation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        TaskItem createdTask;
        using (HttpResponseMessage createResponse = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new CreateTaskRequest { Title = $"Assistant target {Guid.NewGuid():N}"[..28], Notes = "Test approval" },
            ct))
        {
            Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
            createdTask = (await createResponse.Content.ReadFromJsonAsync<TaskItem>(ct))!;
        }

        await using HubConnection connection = new HubConnectionBuilder()
            .WithUrl(_hubUri, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            })
            .Build();

        Channel<RealtimeClientEvent> taskEvents = CreateEventChannel();
        Channel<RealtimeClientEvent> workflowEvents = CreateEventChannel();
        string? activeWorkflowChannel = null;

        using IDisposable handler = connection.On<RealtimeClientEvent>(
            KernRealtimeHub.ClientEventMethod,
            evt =>
            {
                if (string.Equals(evt.Channel, "tasks", StringComparison.Ordinal))
                {
                    taskEvents.Writer.TryWrite(evt);
                }
                else if (activeWorkflowChannel is not null &&
                         string.Equals(evt.Channel, activeWorkflowChannel, StringComparison.Ordinal))
                {
                    workflowEvents.Writer.TryWrite(evt);
                }
            });

        await connection.StartAsync(ct);
        await connection.InvokeAsync("Subscribe", "tasks", ct);

        using HttpResponseMessage startResponse = await client.PostAsJsonAsync(
            new Uri("/api/assistant/runs", UriKind.Relative),
            new { prompt = $"complete task {createdTask.Id}" },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, startResponse.StatusCode);
        using JsonDocument startDoc = await ReadJsonAsync(startResponse, ct);
        Guid runId = startDoc.RootElement.GetProperty("runId").GetGuid();

        activeWorkflowChannel = $"workflows:{runId}";
        await connection.InvokeAsync("Subscribe", activeWorkflowChannel, ct);

        KernQueueWorker worker = factory.Services.GetRequiredService<KernQueueWorker>();
        Assert.True(await DrainQueueAsync(worker, ct) >= 1);

        RealtimeClientEvent approvalEvent = await WaitForEventAsync(workflowEvents.Reader, "agent.approval_required", ct);
        Assert.NotNull(approvalEvent.Payload);
        string tokenId = approvalEvent.Payload.Value.GetProperty("tokenId").GetString()!;
        JsonElement pendingRequest = Assert.Single(approvalEvent.Payload.Value.GetProperty("requests").EnumerateArray());
        Assert.Equal("complete_task", pendingRequest.GetProperty("functionName").GetString());
        string requestId = pendingRequest.GetProperty("requestId").GetString()!;
        Assert.Contains(createdTask.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), pendingRequest.GetProperty("argumentsJson").GetString()!, StringComparison.Ordinal);

        ITaskRepository repository = factory.Services.GetRequiredService<ITaskRepository>();
        Assert.False((await repository.GetAllAsync(ct)).Single(t => t.Id == createdTask.Id).Done);

        using HttpResponseMessage emptyDecisionResponse = await client.PostAsJsonAsync(
            new Uri($"/api/assistant/approvals/{tokenId}", UriKind.Relative),
            new { decisions = Array.Empty<object>() },
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, emptyDecisionResponse.StatusCode);

        using HttpResponseMessage blankRequestIdResponse = await client.PostAsJsonAsync(
            new Uri($"/api/assistant/approvals/{tokenId}", UriKind.Relative),
            new { decisions = new[] { new { requestId = "   ", approved = true } } },
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, blankRequestIdResponse.StatusCode);

        using HttpResponseMessage unknownTokenResponse = await client.PostAsJsonAsync(
            new Uri("/api/assistant/approvals/nonexistent-token-id-1234", UriKind.Relative),
            new { decisions = new[] { new { requestId, approved = true } } },
            ct);
        Assert.Equal(HttpStatusCode.NotFound, unknownTokenResponse.StatusCode);

        using HttpResponseMessage approveResponse = await client.PostAsJsonAsync(
            new Uri($"/api/assistant/approvals/{tokenId}", UriKind.Relative),
            new { decisions = new[] { new { requestId, approved = true, reason = "Approved in test" } } },
            ct);
        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);

        Assert.True(await DrainQueueAsync(worker, ct) >= 1);

        using HttpResponseMessage doneResponse = await client.GetAsync(
            new Uri($"/api/workflows/{runId}", UriKind.Relative),
            ct);
        using JsonDocument doneDoc = await ReadJsonAsync(doneResponse, ct);
        Assert.Equal("Completed", doneDoc.RootElement.GetProperty("run").GetProperty("status").GetString());

        Assert.True((await repository.GetAllAsync(ct)).Single(t => t.Id == createdTask.Id).Done);

        RealtimeClientEvent invalidated = await WaitForEventAsync(taskEvents.Reader, "invalidate", ct);
        Assert.Equal("tasks", invalidated.Channel);

        RealtimeClientEvent deltaEvent = await WaitForEventAsync(workflowEvents.Reader, "agent.delta", ct);
        Assert.False(string.IsNullOrWhiteSpace(deltaEvent.Payload?.GetProperty("delta").GetString()));

        await connection.StopAsync(ct);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));

    private static Channel<RealtimeClientEvent> CreateEventChannel() =>
        Channel.CreateUnbounded<RealtimeClientEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

    private static async Task<RealtimeClientEvent> WaitForEventAsync(
        ChannelReader<RealtimeClientEvent> reader,
        string expectedEvent,
        CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_eventTimeout);

        while (true)
        {
            RealtimeClientEvent evt = await reader.ReadAsync(timeoutCts.Token);
            if (string.Equals(evt.Event, expectedEvent, StringComparison.Ordinal))
            {
                return evt;
            }
        }
    }

    private static async Task<int> DrainQueueAsync(KernQueueWorker worker, CancellationToken ct)
    {
        int processed = 0;
        while (true)
        {
            int count = await worker.ProcessOnceAsync(cancellationToken: ct);
            if (count == 0)
            {
                return processed;
            }

            processed += count;
        }
    }
}
