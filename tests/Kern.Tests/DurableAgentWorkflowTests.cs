using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kern.AI;
using Kern.AI.Testing;
using Kern.AI.Workflows;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Worker;
using Kern.Jobs.Workflows;
using Kern.Realtime;
using Kern.Realtime.Drivers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class DurableAgentWorkflowTests
{
    private const string _defaultPostgres = "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";
    private const string _defaultQueue = "default";
    private const string _agentName = "test.durable";
    private const string _clusterAgentName = "test.cluster.agent";
    private const string _promptSecret = "SensitiveAgentPromptSecret741!";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan[] _zeroBackoff = [TimeSpan.Zero];
    private static readonly string[] _approvalStepKeys = ["agent.turn.0", "agent.approval.0", "agent.turn.1"];

    [Fact]
    public async Task SingleRun_MultiTurnToolCall_CompletesWithoutApproval()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int toolCalls = 0;
        AIFunction weatherTool = AIFunctionFactory.Create((string city) =>
        {
            Interlocked.Increment(ref toolCalls);
            return $"Sunny in {city}";
        }, "get_weather", "Gets weather.");

        using ScriptedChatClient chatClient = new();
        chatClient
            .EnqueueResponse(ToolCall("call-weather", "get_weather", Args("city", "Vienna")))
            .EnqueueResponse((messages, _) =>
            {
                Assert.Contains("Sunny in Vienna", ResultText(messages, "call-weather"), StringComparison.Ordinal);
                return Text("It is sunny in Vienna.");
            });

        await using TestRig rig = CreateRig(new FakeTimeProvider(_fixedNow), chatClient, [weatherTool]);
        WorkflowStartResult started = await rig.Engine.StartAsync(new DurableAgentWorkflow("Weather in Vienna?"), cancellationToken: ct);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));

        Assert.Equal(WorkflowStatus.Completed, (await rig.Engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);
        Assert.Equal((1, 2), (Volatile.Read(ref toolCalls), chatClient.CallCount));
        Assert.Equal(("It is sunny in Vienna.", 0, 1), (rig.Capture.Result!.FinalText, rig.Capture.Result.ApprovalRoundsUsed, rig.Capture.Result.SessionVersion));

        AgentSessionRecord? stored = await rig.Provider.GetRequiredService<IAgentSessionStore>().GetAsync(rig.Capture.Result.SessionId, ct);
        Assert.NotNull(stored);
        Assert.Equal((_agentName, 1), (stored.AgentName, stored.Version));
        Assert.False(string.IsNullOrWhiteSpace(stored.StateJson));
    }

    [Fact]
    public async Task ApprovalGatedTool_PauseApproveAndReplay_DoesNotReRunPriorTurn()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int execCount = 0;
        AITool deployTool = Gated((string target) =>
        {
            Interlocked.Increment(ref execCount);
            return $"deployed:{target}";
        }, "deploy_release", "Deploys a release.");

        using ScriptedChatClient chatClient = new();
        chatClient
            .EnqueueResponse(ToolCall("call-deploy", "deploy_release", Args("target", "prod")))
            .EnqueueResponse((messages, _) =>
            {
                Assert.Contains("deployed:prod", ResultText(messages, "call-deploy"), StringComparison.Ordinal);
                return Text("Release deployed to prod.");
            });

        await using TestRig rig = CreateRig(new FakeTimeProvider(_fixedNow), chatClient, [deployTool]);
        IAgentSessionStore store = rig.Provider.GetRequiredService<IAgentSessionStore>();
        AIAgent agent = rig.Provider.GetRequiredService<IKernAgentRegistry>().GetRequiredAgent(_agentName, rig.Provider);

        const string sessionId = "session-approve-replay";
        WorkflowStartResult started = await rig.Engine.StartAsync(
            new DurableAgentWorkflow("Deploy to prod", sessionId, TimeSpan.FromMinutes(30)), cancellationToken: ct);

        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(WorkflowStatus.Waiting, (await rig.Engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);
        Assert.Equal((0, 1), (Volatile.Read(ref execCount), chatClient.CallCount));

        PendingToolApproval pending = Assert.Single(rig.Capture.PendingApprovals);
        Assert.Equal(("call-deploy", "deploy_release"), (pending.CallId, pending.FunctionName));
        Assert.Contains("prod", pending.ArgumentsJson!, StringComparison.Ordinal);
        await AssertSessionRoundTripsAsync(agent, store, sessionId, expectedVersion: 1, ct);

        AgentApprovalBatchDecision approval = new([new ToolApprovalDecision(pending.RequestId, Approved: true, Reason: "Looks good")]);
        Assert.True((await rig.Engine.ResolveTokenAsync(rig.Capture.TokenId!, approval, ct)).Resolved);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));

        WorkflowRunDetails completed = (await rig.Engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal(WorkflowStatus.Completed, completed.Run.Status);
        Assert.Equal(_approvalStepKeys, completed.Steps.Select(static s => s.StepKey));
        Assert.Equal((1, 2), (Volatile.Read(ref execCount), chatClient.CallCount));
        Assert.Equal(("Release deployed to prod.", 1, 2), (rig.Capture.Result!.FinalText, rig.Capture.Result.ApprovalRoundsUsed, rig.Capture.Result.SessionVersion));
        await AssertSessionRoundTripsAsync(agent, store, sessionId, expectedVersion: 2, ct);
    }

    [Fact]
    public async Task ApprovalGatedTool_Rejected_DoesNotExecuteToolAndCompletes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int execCount = 0;
        string? observedRejection = null;
        AITool deployTool = Gated((string target) =>
        {
            Interlocked.Increment(ref execCount);
            return $"deployed:{target}";
        }, "deploy_release", "Deploys a release.");

        using ScriptedChatClient chatClient = new();
        chatClient
            .EnqueueResponse(ToolCall("call-reject", "deploy_release", Args("target", "staging")))
            .EnqueueResponse((messages, _) =>
            {
                observedRejection = ResultText(messages, "call-reject");
                return Text("Deployment cancelled.");
            });

        await using TestRig rig = CreateRig(new FakeTimeProvider(_fixedNow), chatClient, [deployTool]);
        WorkflowStartResult started = await rig.Engine.StartAsync(
            new DurableAgentWorkflow("Deploy to staging", ApprovalTimeout: TimeSpan.FromMinutes(30)), cancellationToken: ct);

        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(0, Volatile.Read(ref execCount));
        PendingToolApproval pending = Assert.Single(rig.Capture.PendingApprovals);

        AgentApprovalBatchDecision rejection = new([new ToolApprovalDecision(pending.RequestId, Approved: false, Reason: "Denied")]);
        Assert.True((await rig.Engine.ResolveTokenAsync(rig.Capture.TokenId!, rejection, ct)).Resolved);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));

        Assert.Equal(WorkflowStatus.Completed, (await rig.Engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);
        Assert.Equal((0, 2), (Volatile.Read(ref execCount), chatClient.CallCount));
        Assert.Contains("Denied", observedRejection!, StringComparison.Ordinal);
        Assert.Equal(("Deployment cancelled.", 1), (rig.Capture.Result!.FinalText, rig.Capture.Result.ApprovalRoundsUsed));
    }

    [Fact]
    public async Task ApprovalBatch_MultipleToolsInOneTurn_ApproveOneRejectOne_AndRejectsInvalidDecision()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        WorkflowRunDetails missing = await RunInvalidBatchAsync(includeUnknownId: false, ct);
        Assert.Equal((WorkflowStatus.Failed, nameof(InvalidOperationException)), (missing.Run.Status, missing.Run.FailureType));
        Assert.Contains("Missing tool approval decision", missing.Run.FailureMessage, StringComparison.Ordinal);

        WorkflowRunDetails unknown = await RunInvalidBatchAsync(includeUnknownId: true, ct);
        Assert.Equal((WorkflowStatus.Failed, nameof(InvalidOperationException)), (unknown.Run.Status, unknown.Run.FailureType));
        Assert.Contains("Unknown tool approval RequestId", unknown.Run.FailureMessage, StringComparison.Ordinal);

        (int countA, int countB) = (0, 0);
        using ScriptedChatClient chatClient = new();
        chatClient
            .EnqueueResponse(DualToolCall())
            .EnqueueResponse((messages, _) =>
            {
                Assert.Contains("ran-a", ResultText(messages, "call-a"), StringComparison.Ordinal);
                Assert.Contains("Blocked", ResultText(messages, "call-b"), StringComparison.Ordinal);
                return Text("Partial batch applied.");
            });

        await using TestRig rig = CreateRig(
            new FakeTimeProvider(_fixedNow), chatClient, CreateDualTools(() => Interlocked.Increment(ref countA), () => Interlocked.Increment(ref countB)));
        WorkflowStartResult started = await rig.Engine.StartAsync(
            new DurableAgentWorkflow("Run both tools", ApprovalTimeout: TimeSpan.FromMinutes(30)), cancellationToken: ct);

        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(2, rig.Capture.PendingApprovals.Count);
        PendingToolApproval reqA = rig.Capture.PendingApprovals.Single(static r => string.Equals(r.FunctionName, "tool_a", StringComparison.Ordinal));
        PendingToolApproval reqB = rig.Capture.PendingApprovals.Single(static r => string.Equals(r.FunctionName, "tool_b", StringComparison.Ordinal));

        AgentApprovalBatchDecision mixed = new([
            new ToolApprovalDecision(reqA.RequestId, Approved: true, Reason: "OK"),
            new ToolApprovalDecision(reqB.RequestId, Approved: false, Reason: "Blocked"),
        ]);
        Assert.True((await rig.Engine.ResolveTokenAsync(rig.Capture.TokenId!, mixed, ct)).Resolved);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));

        Assert.Equal(WorkflowStatus.Completed, (await rig.Engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);
        Assert.Equal((1, 0, 2), (Volatile.Read(ref countA), Volatile.Read(ref countB), chatClient.CallCount));
        Assert.Equal(("Partial batch applied.", 1), (rig.Capture.Result!.FinalText, rig.Capture.Result.ApprovalRoundsUsed));
    }

    [Fact]
    public async Task ApprovalTimeout_ThrowsWorkflowTokenTimeout()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        int execCount = 0;
        using ScriptedChatClient chatClient = new();
        chatClient.EnqueueResponse(ToolCall("call-timeout", "slow_op", Args()));
        await using TestRig rig = CreateRig(clock, chatClient, [Gated(() => { Interlocked.Increment(ref execCount); return "nope"; }, "slow_op", "Gated.")]);
        WorkflowStartResult started = await rig.Engine.StartAsync(
            new DurableAgentWorkflow("Run slow op", ApprovalTimeout: TimeSpan.FromSeconds(5)), cancellationToken: ct);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(WorkflowStatus.Waiting, (await rig.Engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        WorkflowRunDetails failed = (await rig.Engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal((WorkflowStatus.Failed, nameof(WorkflowTokenTimeoutException)), (failed.Run.Status, failed.Run.FailureType));
        Assert.Equal("expired", Assert.Single(failed.Tokens).Status);
        Assert.Equal(0, Volatile.Read(ref execCount));
    }

    [Fact]
    public async Task MaxApprovalRounds_Exceeded_FailsWorkflow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int execCount = 0;
        using ScriptedChatClient chatClient = new();
        chatClient
            .EnqueueResponse(ToolCall("call-loop-0", "loop_op", Args("step", 0)))
            .EnqueueResponse(ToolCall("call-loop-1", "loop_op", Args("step", 1)));
        await using TestRig rig = CreateRig(new FakeTimeProvider(_fixedNow), chatClient,
            [Gated((int step) => { Interlocked.Increment(ref execCount); return $"step-{step}"; }, "loop_op", "Loops.")]);
        WorkflowStartResult started = await rig.Engine.StartAsync(
            new DurableAgentWorkflow("Loop forever", ApprovalTimeout: TimeSpan.FromMinutes(30), MaxApprovalRounds: 1), cancellationToken: ct);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        PendingToolApproval pending = Assert.Single(rig.Capture.PendingApprovals);
        Assert.True((await rig.Engine.ResolveTokenAsync(
            rig.Capture.TokenId!, new AgentApprovalBatchDecision([new ToolApprovalDecision(pending.RequestId, Approved: true)]), ct)).Resolved);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        WorkflowRunDetails failed = (await rig.Engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal((WorkflowStatus.Failed, nameof(InvalidOperationException)), (failed.Run.Status, failed.Run.FailureType));
        Assert.Contains("maximum approval rounds", failed.Run.FailureMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((1, 2), (Volatile.Read(ref execCount), chatClient.CallCount));
    }

    [Fact]
    public async Task StreamingDeltas_AndApprovalRequired_BroadcastToRealtimeChannel()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using InMemoryRealtimeBackplane backplane = new();
        ConcurrentQueue<RealtimeMessage> events = new();
        await using IAsyncDisposable sub = await backplane.SubscribeAsync((msg, _) => { events.Enqueue(msg); return ValueTask.CompletedTask; }, ct);
        using ScriptedChatClient chatClient = new();
        chatClient
            .EnqueueResponse(ToolCall("call-stream", "stream_op", Args()))
            .EnqueueResponse(Text("Streamed approval result."));
        await using TestRig rig = CreateRig(new FakeTimeProvider(_fixedNow), chatClient, [Gated(() => "stream-ok", "stream_op", "Gated.")],
            services =>
            {
                services.AddSingleton<IRealtimeBackplane>(backplane);
                services.AddSingleton<IKernBroadcaster, KernBroadcaster>();
            });
        const string sessionId = "session-stream-check";
        WorkflowStartResult started = await rig.Engine.StartAsync(
            new DurableAgentWorkflow(_promptSecret, sessionId, TimeSpan.FromMinutes(30), StreamToRunChannel: true), cancellationToken: ct);
        string channel = $"workflows:{started.RunId:N}";
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        RealtimeMessage approvalMsg = await WaitForEventAsync(events, channel, "agent.approval_required", ct);
        AgentSessionRecord storedSession = (await rig.Provider.GetRequiredService<IAgentSessionStore>().GetAsync(sessionId, ct))!;
        Assert.Contains(rig.Capture.TokenId!, approvalMsg.PayloadJson!, StringComparison.Ordinal);
        Assert.Contains("stream_op", approvalMsg.PayloadJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(_promptSecret, approvalMsg.PayloadJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(storedSession.StateJson, approvalMsg.PayloadJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("stateJson", approvalMsg.PayloadJson!, StringComparison.OrdinalIgnoreCase);
        PendingToolApproval pending = Assert.Single(rig.Capture.PendingApprovals);
        Assert.True((await rig.Engine.ResolveTokenAsync(
            rig.Capture.TokenId!, new AgentApprovalBatchDecision([new ToolApprovalDecision(pending.RequestId, Approved: true)]), ct)).Resolved);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        _ = await WaitForEventAsync(events, channel, "agent.delta", ct);
        Assert.Equal(WorkflowStatus.Completed, (await rig.Engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);
        StringBuilder deltas = new();
        foreach (RealtimeMessage msg in events.Where(e => string.Equals(e.Channel, channel, StringComparison.Ordinal) && string.Equals(e.Event, "agent.delta", StringComparison.Ordinal)))
        {
            using JsonDocument doc = JsonDocument.Parse(msg.PayloadJson!);
            deltas.Append(doc.RootElement.GetProperty("delta").GetString());
        }
        Assert.Equal("Streamed approval result.", deltas.ToString());
    }

    [Fact]
    public async Task MultiNodePostgres_TwoWorkersRunDurableAgentApprovalWorkflow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int workflowCount = 6;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct);

        ClusterAgentTracker tracker = new();
        await using ServiceProvider node1 = CreatePostgresProvider(database.ConnectionString, "node-1", tracker);
        await using ServiceProvider node2 = CreatePostgresProvider(database.ConnectionString, "node-2", tracker);

        await node1.GetRequiredService<IQueueDriver>().EnsureSchemaAsync(ct);
        await node1.GetRequiredService<IWorkflowStore>().EnsureSchemaAsync(ct);
        await node1.GetRequiredService<IAgentSessionStore>().EnsureSchemaAsync(ct);

        IKernWorkflowEngine engine1 = node1.GetRequiredService<IKernWorkflowEngine>();
        IKernWorkflowEngine engine2 = node2.GetRequiredService<IKernWorkflowEngine>();
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
        using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
        Task[] workers =
        [
            node1.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token),
            node2.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token),
        ];

        try
        {
            Guid[] runIds = new Guid[workflowCount];
            for (int i = 0; i < workflowCount; i++)
            {
                WorkflowStartResult started = await (i % 2 == 0 ? engine1 : engine2)
                    .StartAsync(new ClusterAgentWorkflow(i), cancellationToken: timeoutCts.Token);
                Assert.True(started.Created);
                runIds[i] = started.RunId;
            }

            await WaitForAllStatusAsync(engine1, runIds, WorkflowStatus.Waiting, workers, timeoutCts.Token);
            Assert.Empty(tracker.ToolExecCounts);

            for (int i = 0; i < workflowCount; i++)
            {
                (string tokenId, PendingToolApproval approval) = tracker.PendingByIndex[i];
                AgentApprovalBatchDecision decision = new([new ToolApprovalDecision(approval.RequestId, Approved: true, Reason: $"approved-{i}")]);
                Assert.True((await (i % 2 == 0 ? engine2 : engine1).ResolveTokenAsync(tokenId, decision, timeoutCts.Token)).Resolved);
            }

            await WaitForAllStatusAsync(engine2, runIds, WorkflowStatus.Completed, workers, timeoutCts.Token);
        }
        finally
        {
            await workerCts.CancelAsync();
            await Task.WhenAll(workers);
        }

        Assert.Equal(workflowCount, tracker.ToolExecCounts.Count);
        Assert.All(tracker.ToolExecCounts.Values, static count => Assert.Equal(1, count));
        IAgentSessionStore sessionStore = node1.GetRequiredService<IAgentSessionStore>();
        AIAgent agent = node1.GetRequiredService<IKernAgentRegistry>().GetRequiredAgent(_clusterAgentName, node1);
        for (int i = 0; i < workflowCount; i++)
        {
            KernAgentRunResult result = tracker.ResultsByIndex[i];
            Assert.Equal(($"completed:applied:{i}", 1, 2), (result.FinalText, result.ApprovalRoundsUsed, result.SessionVersion));
            await AssertSessionRoundTripsAsync(agent, sessionStore, result.SessionId, expectedVersion: 2, ct);
        }
    }

    private static async Task<WorkflowRunDetails> RunInvalidBatchAsync(bool includeUnknownId, CancellationToken ct)
    {
        (int countA, int countB) = (0, 0);
        using ScriptedChatClient chatClient = new();
        chatClient.EnqueueResponse(DualToolCall());

        await using TestRig rig = CreateRig(
            new FakeTimeProvider(_fixedNow), chatClient, CreateDualTools(() => Interlocked.Increment(ref countA), () => Interlocked.Increment(ref countB)));
        WorkflowStartResult started = await rig.Engine.StartAsync(
            new DurableAgentWorkflow("Run both tools", ApprovalTimeout: TimeSpan.FromMinutes(30)), cancellationToken: ct);

        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        PendingToolApproval reqA = rig.Capture.PendingApprovals.Single(static r => string.Equals(r.FunctionName, "tool_a", StringComparison.Ordinal));
        List<ToolApprovalDecision> decisions = [new(reqA.RequestId, Approved: true)];
        if (includeUnknownId)
        {
            decisions.Add(new ToolApprovalDecision("unknown-request-id", Approved: false));
        }

        Assert.True((await rig.Engine.ResolveTokenAsync(rig.Capture.TokenId!, new AgentApprovalBatchDecision(decisions), ct)).Resolved);
        Assert.Equal(1, await rig.Worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal((0, 0), (Volatile.Read(ref countA), Volatile.Read(ref countB)));
        return (await rig.Engine.GetDetailsAsync(started.RunId, ct))!;
    }

    private static Dictionary<string, object?> Args() => new(StringComparer.Ordinal);
    private static Dictionary<string, object?> Args(string key, object? value) => new(StringComparer.Ordinal) { [key] = value };
    private static ApprovalRequiredAIFunction Gated(Delegate method, string name, string description) => new(AIFunctionFactory.Create(method, name, description));
    private static AITool[] CreateDualTools(Action onA, Action onB) => [Gated(() => { onA(); return "ran-a"; }, "tool_a", "A."), Gated(() => { onB(); return "ran-b"; }, "tool_b", "B.")];
    private static ChatResponse DualToolCall() => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-a", "tool_a", Args()), new FunctionCallContent("call-b", "tool_b", Args())]));
    private static ChatResponse ToolCall(string callId, string name, IDictionary<string, object?> args) => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, name, args)]));
    private static ChatResponse Text(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static string ResultText(IReadOnlyList<ChatMessage> messages, string callId) =>
        Convert.ToString(messages.SelectMany(static m => m.Contents).OfType<FunctionResultContent>()
            .Last(r => string.Equals(r.CallId, callId, StringComparison.Ordinal)).Result, CultureInfo.InvariantCulture) ?? string.Empty;

    private static async Task AssertSessionRoundTripsAsync(AIAgent agent, IAgentSessionStore store, string sessionId, int expectedVersion, CancellationToken ct)
    {
        AgentSessionRecord? record = await store.GetAsync(sessionId, ct);
        Assert.NotNull(record);
        Assert.Equal(expectedVersion, record.Version);
        using JsonDocument doc = JsonDocument.Parse(record.StateJson);
        AgentSession restored = await agent.DeserializeSessionAsync(doc.RootElement, cancellationToken: ct);
        JsonElement reserialized = await agent.SerializeSessionAsync(restored, cancellationToken: ct);
        Assert.Equal(JsonValueKind.Object, reserialized.ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(reserialized.GetRawText()));
    }

    private static async Task<RealtimeMessage> WaitForEventAsync(ConcurrentQueue<RealtimeMessage> events, string channel, string eventName, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            RealtimeMessage? match = events.FirstOrDefault(e =>
                string.Equals(e.Channel, channel, StringComparison.Ordinal) &&
                string.Equals(e.Event, eventName, StringComparison.Ordinal));
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), timeoutCts.Token);
        }
    }

    private static async Task WaitForAllStatusAsync(IKernWorkflowEngine engine, Guid[] runIds, WorkflowStatus expected, Task[] workers, CancellationToken ct)
    {
        while (true)
        {
            foreach (Task worker in workers)
            {
                if (worker.IsFaulted)
                {
                    await worker;
                }
            }
            int matching = 0;
            foreach (Guid runId in runIds)
            {
                WorkflowRunDetails? details = await engine.GetDetailsAsync(runId, ct);
                if (details?.Run.Status is WorkflowStatus.Failed or WorkflowStatus.Cancelled)
                {
                    Assert.Fail($"Workflow {runId} ended as {details.Run.Status}: {details.Run.FailureType} - {details.Run.FailureMessage}");
                }
                if (details?.Run.Status == expected)
                {
                    matching++;
                }
            }
            if (matching == runIds.Length)
            {
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
        }
    }

    private static TestRig CreateRig(TimeProvider timeProvider, IChatClient chatClient, IList<AITool> tools, Action<IServiceCollection>? configure = null)
    {
        AgentCapture capture = new();
        ServiceCollection services = CreateBaseServices(timeProvider);
        services.AddSingleton(capture);
        configure?.Invoke(services);
        services.AddKernAI(ai => ai.RegisterAgent(_agentName, sp =>
            chatClient.AsAIAgent(instructions: "Execute requested tools.", name: _agentName, tools: tools, loggerFactory: NullLoggerFactory.Instance, services: sp)));
        services.AddKernJobs(static jobs => jobs.RegisterWorkflow<DurableAgentWorkflow, DurableAgentWorkflowHandler>("test.durable.agent", static wf => { wf.MaxAttempts = 1; wf.Backoff = _zeroBackoff; }));
        ServiceProvider provider = services.BuildServiceProvider();
        return new TestRig(provider, provider.GetRequiredService<IKernWorkflowEngine>(), provider.GetRequiredService<KernQueueWorker>(), capture);
    }

    private static ServiceProvider CreatePostgresProvider(string connectionString, string workerId, ClusterAgentTracker tracker)
    {
        ServiceCollection services = CreateBaseServices(TimeProvider.System);
        services.AddSingleton(tracker);
        services.AddKernAI(ai =>
        {
            ai.PostgresConnectionString = connectionString;
            ai.RegisterAgent(_clusterAgentName, sp =>
            {
                AITool tool = Gated((int index) => { tracker.ToolExecCounts.AddOrUpdate(index, 1, static (_, c) => c + 1); return $"applied:{index}"; }, "cluster_approve_op", "Cluster op.");
                return new ClusterChatClient().AsAIAgent(instructions: "Execute cluster operations.", name: _clusterAgentName, tools: [tool], loggerFactory: NullLoggerFactory.Instance, services: sp);
            });
        });
        services.AddKernJobs(jobs =>
        {
            (jobs.DefaultQueue, jobs.WorkerId, jobs.PostgresConnectionString) = (_defaultQueue, workerId, connectionString);
            (jobs.MaxConcurrency, jobs.BatchSize) = (4, 8);
            (jobs.Lease, jobs.Heartbeat, jobs.ReapInterval) = (TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15));
            (jobs.IdlePollMin, jobs.IdlePollMax) = (TimeSpan.FromMilliseconds(15), TimeSpan.FromMilliseconds(80));
            jobs.RegisterWorkflow<ClusterAgentWorkflow, ClusterAgentWorkflowHandler>("test.cluster.agent", static wf => { wf.MaxAttempts = 1; wf.Backoff = _zeroBackoff; });
        });
        return services.BuildServiceProvider();
    }

    private static ServiceCollection CreateBaseServices(TimeProvider timeProvider)
    {
        ServiceCollection services = new();
        services.AddSingleton(timeProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        return services;
    }

    private static string GetAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") is { Length: > 0 } configured && !string.IsNullOrWhiteSpace(configured) ? configured : _defaultPostgres;

    private sealed record TestRig(ServiceProvider Provider, IKernWorkflowEngine Engine, KernQueueWorker Worker, AgentCapture Capture) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private sealed record DurableAgentWorkflow(
        string Prompt, string? SessionId = null, TimeSpan? ApprovalTimeout = null, int? MaxApprovalRounds = null, bool StreamToRunChannel = false) : IKernWorkflow;
    private sealed record ClusterAgentWorkflow(int Index) : IKernWorkflow;

    private sealed class AgentCapture
    {
        public string? TokenId { get; set; }
        public IReadOnlyList<PendingToolApproval> PendingApprovals { get; set; } = [];
        public KernAgentRunResult? Result { get; set; }
    }

    private sealed class ClusterAgentTracker
    {
        public ConcurrentDictionary<int, int> ToolExecCounts { get; } = new();
        public ConcurrentDictionary<int, (string TokenId, PendingToolApproval Approval)> PendingByIndex { get; } = new();
        public ConcurrentDictionary<int, KernAgentRunResult> ResultsByIndex { get; } = new();
    }

    private sealed class DurableAgentWorkflowHandler(IServiceProvider services, AgentCapture capture) : IKernWorkflowHandler<DurableAgentWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, DurableAgentWorkflow workflow, CancellationToken ct) =>
            capture.Result = await run.RunAgentAsync(services, _agentName, workflow.Prompt, new KernAgentRunOptions
            {
                SessionId = workflow.SessionId,
                ApprovalTimeout = workflow.ApprovalTimeout,
                MaxApprovalRounds = workflow.MaxApprovalRounds,
                StreamChannel = workflow.StreamToRunChannel ? $"workflows:{run.RunId:N}" : null,
                OnApprovalRequired = (tokenId, requests, _) => { capture.TokenId = tokenId; capture.PendingApprovals = requests; return Task.CompletedTask; },
            }, ct);
    }

    private sealed class ClusterAgentWorkflowHandler(IServiceProvider services, ClusterAgentTracker tracker) : IKernWorkflowHandler<ClusterAgentWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, ClusterAgentWorkflow workflow, CancellationToken ct) =>
            tracker.ResultsByIndex[workflow.Index] = await run.RunAgentAsync(services, _clusterAgentName, $"run:{workflow.Index}", new KernAgentRunOptions
            {
                ApprovalTimeout = TimeSpan.FromMinutes(5),
                OnApprovalRequired = (tokenId, requests, _) => { tracker.PendingByIndex[workflow.Index] = (tokenId, Assert.Single(requests)); return Task.CompletedTask; },
            }, ct);
    }

    private sealed class ClusterChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<ChatMessage> list = [.. messages];
            FunctionResultContent? toolResult = list.SelectMany(static m => m.Contents).OfType<FunctionResultContent>().LastOrDefault();
            if (toolResult is not null)
            {
                return Task.FromResult(Text($"completed:{Convert.ToString(toolResult.Result, CultureInfo.InvariantCulture)}"));
            }
            int index = int.Parse(list.Last(static m => m.Role == ChatRole.User).Text["run:".Length..], CultureInfo.InvariantCulture);
            return Task.FromResult(ToolCall($"call-{index}", "cluster_approve_op", Args("index", index)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ChatResponse response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (ChatResponseUpdate update in response.ToChatResponseUpdates())
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
