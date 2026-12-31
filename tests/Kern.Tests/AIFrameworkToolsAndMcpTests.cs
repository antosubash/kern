using System.IO.Pipelines;
using System.Text.Json;
using Kern.AI;
using Kern.AI.Tools;
using Kern.Jobs;
using Kern.Jobs.Workflows;
using Kern.Realtime;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Kern.Tests;

public sealed class AIFrameworkToolsAndMcpTests
{
    private const string _secretPayload = "SECRET_PAYLOAD_DO_NOT_LEAK_9182";
    private const string _secretException = "SECRET_EXCEPTION_DO_NOT_LEAK_7364";
    private const string _secretWorkflowInput = "SECRET_WORKFLOW_INPUT_5541";
    private const string _secretStepOutput = "SECRET_STEP_OUTPUT_3329";
    private const string _secretTokenPayload = "SECRET_TOKEN_PAYLOAD_1107";
    private const string _secretFailureMessage = "SECRET_FAILURE_MESSAGE_8821";
    private const string _secretTokenId = "SECRET_BEARER_TOKEN_ID_6642";
    private const string _secretHeaderValue = "Bearer s3cr3t-mcp-header-token";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _allowedRemoteTools = ["search_docs", "read_page"];
    private static readonly string[] _blankAllowedTools = ["valid_tool", "   "];
    private static readonly string[] _echoAndReadTools = ["echo_tool", "auto_read_tool"];
    private static readonly string[] _expectedExposedMcpTools = ["auto_read_tool", "echo_tool"];
    private static readonly string[] _getMethods = ["GET"];
    private static readonly string[] _expectedBuiltInToolNames =
    [
        "kern_list_routes",
        "kern_queue_status",
        "kern_queue_failed",
        "kern_queue_retry_failed",
        "kern_workflow_list",
        "kern_workflow_status",
        "kern_workflow_cancel",
        "kern_realtime_channels",
        "kern_realtime_invalidate",
        "kern_realtime_broadcast",
    ];
    private static readonly string[] _mutationToolNames =
    [
        "kern_queue_retry_failed",
        "kern_workflow_cancel",
        "kern_realtime_invalidate",
        "kern_realtime_broadcast",
    ];

    [Fact]
    public void DescribeBuiltInTools_ReturnsTenExpectedDescriptors()
    {
        IReadOnlyList<KernBuiltInToolDescriptor> descriptors = KernFrameworkTools.DescribeBuiltInTools();

        Assert.Equal(10, descriptors.Count);
        Assert.Equal(_expectedBuiltInToolNames, descriptors.Select(static d => d.Name));

        Assert.Equal(1, descriptors.Count(static d => string.Equals(d.Subsystem, "routing", StringComparison.Ordinal)));
        Assert.Equal(3, descriptors.Count(static d => string.Equals(d.Subsystem, "queues", StringComparison.Ordinal)));
        Assert.Equal(3, descriptors.Count(static d => string.Equals(d.Subsystem, "workflows", StringComparison.Ordinal)));
        Assert.Equal(3, descriptors.Count(static d => string.Equals(d.Subsystem, "realtime", StringComparison.Ordinal)));

        foreach (KernBuiltInToolDescriptor descriptor in descriptors)
        {
            bool expectedMutation = _mutationToolNames.Contains(descriptor.Name, StringComparer.Ordinal);
            Assert.Equal(expectedMutation, descriptor.IsMutation);
            Assert.Equal(expectedMutation, descriptor.RequiresApprovalByDefault);
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Description));
        }
    }

    [Fact]
    public async Task CreateAll_OmitsToolsWhenOptionalSubsystemsAreAbsent()
    {
        ServiceCollection services = new();
        await using ServiceProvider provider = services.BuildServiceProvider();

        IReadOnlyList<AITool> tools = KernFrameworkTools.CreateAll(
            provider,
            new KernFrameworkToolOptions { IncludeMutations = true });

        Assert.Empty(tools);
        Assert.Empty(KernFrameworkTools.CreateReadOnly(provider));
    }

    [Fact]
    public async Task RoutingTool_ListsRegisteredRoutes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RouteEndpoint endpoint = new(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/api/tasks/{id:int}"),
            order: 0,
            new EndpointMetadataCollection(
                new HttpMethodMetadata(_getMethods),
                new EndpointNameMetadata("tasks.get")),
            displayName: "tasks.get");

        ServiceCollection services = new();
        services.AddSingleton<EndpointDataSource>(new DefaultEndpointDataSource(endpoint));
        await using ServiceProvider provider = services.BuildServiceProvider();

        AIFunction tool = GetFunction(KernFrameworkTools.CreateRoutingTools(provider), "kern_list_routes");
        string json = ToJson(await tool.InvokeAsync(new AIFunctionArguments(), ct));

        Assert.Contains("/api/tasks/{id:int}", json, StringComparison.Ordinal);
        Assert.Contains("GET", json, StringComparison.Ordinal);
        Assert.Contains("tasks.get", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueueTools_InspectRedactedFailuresValidateInputsAndWrapMutations()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeQueueDriver queueDriver = new();

        ServiceCollection services = new();
        services.AddSingleton<IQueueDriver>(queueDriver);
        await using ServiceProvider provider = services.BuildServiceProvider();

        IReadOnlyList<AITool> defaultMutationTools = KernFrameworkTools.CreateQueueTools(provider, includeMutations: true);
        Assert.IsType<ApprovalRequiredAIFunction>(FindTool(defaultMutationTools, "kern_queue_retry_failed"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(FindTool(defaultMutationTools, "kern_queue_status"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(FindTool(defaultMutationTools, "kern_queue_failed"));

        AIFunction statusTool = GetFunction(defaultMutationTools, "kern_queue_status");
        string statusJson = ToJson(await statusTool.InvokeAsync(new AIFunctionArguments { ["queue"] = "emails" }, ct));
        Assert.Contains("emails", statusJson, StringComparison.Ordinal);
        Assert.Contains("4", statusJson, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            statusTool.InvokeAsync(new AIFunctionArguments { ["queue"] = "   " }, ct).AsTask());

        AIFunction failedTool = GetFunction(defaultMutationTools, "kern_queue_failed");
        string failedJson = ToJson(await failedTool.InvokeAsync(new AIFunctionArguments { ["limit"] = 999 }, ct));
        Assert.Equal(50, queueDriver.LastFailedLimit);
        Assert.Contains("SendEmailJob", failedJson, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", failedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretPayload, failedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretException, failedJson, StringComparison.Ordinal);

        _ = await failedTool.InvokeAsync(new AIFunctionArguments { ["limit"] = -10 }, ct);
        Assert.Equal(1, queueDriver.LastFailedLimit);

        IReadOnlyList<AITool> unapprovedTools = KernFrameworkTools.CreateQueueTools(
            provider,
            includeMutations: true,
            requireApprovalForMutations: false);
        AIFunction retryTool = GetFunction(unapprovedTools, "kern_queue_retry_failed");
        Assert.IsNotType<ApprovalRequiredAIFunction>(retryTool);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            retryTool.InvokeAsync(new AIFunctionArguments { ["failedJobId"] = 0L }, ct).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            retryTool.InvokeAsync(new AIFunctionArguments { ["failedJobId"] = -3L }, ct).AsTask());

        string retryJson = ToJson(await retryTool.InvokeAsync(new AIFunctionArguments { ["failedJobId"] = 42L }, ct));
        Assert.Equal(42L, queueDriver.LastRetriedJobId);
        Assert.Contains("1", retryJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkflowTools_FilterStatusRedactSecretsAndWrapCancel()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Guid runId = Guid.CreateVersion7();
        FakeWorkflowEngine workflowEngine = new(runId);

        ServiceCollection services = new();
        services.AddSingleton<IKernWorkflowEngine>(workflowEngine);
        await using ServiceProvider provider = services.BuildServiceProvider();

        IReadOnlyList<AITool> defaultTools = KernFrameworkTools.CreateWorkflowTools(provider, includeMutations: true);
        Assert.IsType<ApprovalRequiredAIFunction>(FindTool(defaultTools, "kern_workflow_cancel"));

        AIFunction listTool = GetFunction(defaultTools, "kern_workflow_list");
        string listJson = ToJson(await listTool.InvokeAsync(
            new AIFunctionArguments { ["status"] = "waiting", ["limit"] = 500 },
            ct));
        Assert.Equal(WorkflowStatus.Waiting, workflowEngine.LastListStatus);
        Assert.Equal(50, workflowEngine.LastListLimit);
        Assert.Contains("approval.flow", listJson, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretFailureMessage, listJson, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            listTool.InvokeAsync(new AIFunctionArguments { ["status"] = "1" }, ct).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            listTool.InvokeAsync(new AIFunctionArguments { ["status"] = "bogus" }, ct).AsTask());

        AIFunction statusTool = GetFunction(defaultTools, "kern_workflow_status");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            statusTool.InvokeAsync(new AIFunctionArguments { ["runId"] = Guid.Empty }, ct).AsTask());

        string statusJson = ToJson(await statusTool.InvokeAsync(new AIFunctionArguments { ["runId"] = runId }, ct));
        Assert.Contains("approval.flow", statusJson, StringComparison.Ordinal);
        Assert.Contains("step.one", statusJson, StringComparison.Ordinal);
        Assert.Contains("wait.approval", statusJson, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretWorkflowInput, statusJson, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretStepOutput, statusJson, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretTokenPayload, statusJson, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretFailureMessage, statusJson, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretTokenId, statusJson, StringComparison.Ordinal);

        IReadOnlyList<AITool> unapprovedTools = KernFrameworkTools.CreateWorkflowTools(
            provider,
            includeMutations: true,
            requireApprovalForMutations: false);
        AIFunction cancelTool = GetFunction(unapprovedTools, "kern_workflow_cancel");
        Assert.IsNotType<ApprovalRequiredAIFunction>(cancelTool);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            cancelTool.InvokeAsync(new AIFunctionArguments { ["runId"] = Guid.Empty }, ct).AsTask());

        string cancelJson = ToJson(await cancelTool.InvokeAsync(new AIFunctionArguments { ["runId"] = runId }, ct));
        Assert.Equal(runId, workflowEngine.LastCancelledRunId);
        Assert.Contains("true", cancelJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RealtimeTools_ListChannelsWrapMutationsAndValidateInputs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeBroadcaster broadcaster = new();
        KernRealtimeOptions realtimeOptions = new();
        realtimeOptions.AddPublicChannel("public.news");
        realtimeOptions.AddChannel("tenant.{id}");

        ServiceCollection services = new();
        services.AddSingleton(realtimeOptions);
        services.AddSingleton<IKernBroadcaster>(broadcaster);
        await using ServiceProvider provider = services.BuildServiceProvider();

        IReadOnlyList<AITool> defaultTools = KernFrameworkTools.CreateRealtimeTools(provider, includeMutations: true);
        Assert.IsType<ApprovalRequiredAIFunction>(FindTool(defaultTools, "kern_realtime_invalidate"));
        Assert.IsType<ApprovalRequiredAIFunction>(FindTool(defaultTools, "kern_realtime_broadcast"));

        AIFunction channelsTool = GetFunction(defaultTools, "kern_realtime_channels");
        string channelsJson = ToJson(await channelsTool.InvokeAsync(new AIFunctionArguments(), ct));
        Assert.Contains("public.news", channelsJson, StringComparison.Ordinal);
        Assert.Contains("tenant.{id}", channelsJson, StringComparison.Ordinal);

        IReadOnlyList<AITool> unapprovedTools = KernFrameworkTools.CreateRealtimeTools(
            provider,
            includeMutations: true,
            requireApprovalForMutations: false);
        AIFunction invalidateTool = GetFunction(unapprovedTools, "kern_realtime_invalidate");
        AIFunction broadcastTool = GetFunction(unapprovedTools, "kern_realtime_broadcast");
        Assert.IsNotType<ApprovalRequiredAIFunction>(invalidateTool);
        Assert.IsNotType<ApprovalRequiredAIFunction>(broadcastTool);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            invalidateTool.InvokeAsync(new AIFunctionArguments { ["channel"] = "   " }, ct).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            broadcastTool.InvokeAsync(new AIFunctionArguments { ["channel"] = "   ", ["eventName"] = "ping" }, ct).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            broadcastTool.InvokeAsync(new AIFunctionArguments { ["channel"] = "tasks", ["eventName"] = "   " }, ct).AsTask());
        await Assert.ThrowsAnyAsync<JsonException>(() =>
            broadcastTool.InvokeAsync(
                new AIFunctionArguments { ["channel"] = "tasks", ["eventName"] = "updated", ["payloadJson"] = "{not-json" },
                ct).AsTask());

        string invalidateJson = ToJson(await invalidateTool.InvokeAsync(
            new AIFunctionArguments { ["channel"] = " tasks " },
            ct));
        Assert.Equal("tasks", broadcaster.LastInvalidatedChannel);
        Assert.Contains("true", invalidateJson, StringComparison.OrdinalIgnoreCase);

        string broadcastJson = ToJson(await broadcastTool.InvokeAsync(
            new AIFunctionArguments
            {
                ["channel"] = " tasks ",
                ["eventName"] = " updated ",
                ["payloadJson"] = "{\"id\":7}",
            },
            ct));
        Assert.Equal("tasks", broadcaster.LastBroadcastChannel);
        Assert.Equal("updated", broadcaster.LastBroadcastEvent);
        Assert.NotNull(broadcaster.LastBroadcastPayload);
        Assert.Contains("7", ToJson(broadcaster.LastBroadcastPayload), StringComparison.Ordinal);
        Assert.Contains("true", broadcastJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HostedTools_CreateRemoteMcpTool_ValidatesUriAndOptions()
    {
        HostedMcpServerTool httpsTool = KernHostedTools.CreateRemoteMcpTool(
            "docs",
            new Uri("https://mcp.example.com/sse"),
            _allowedRemoteTools,
            requireApproval: true);
        Assert.Equal("docs", httpsTool.ServerName);
        Assert.Equal(_allowedRemoteTools, httpsTool.AllowedTools);
        Assert.Equal(HostedMcpServerToolApprovalMode.AlwaysRequire, httpsTool.ApprovalMode);

        HostedMcpServerTool loopbackTool = KernHostedTools.CreateRemoteMcpTool(
            "local-docs",
            new Uri("http://127.0.0.1:4321/mcp"),
            requireApproval: false);
        Assert.Equal(HostedMcpServerToolApprovalMode.NeverRequire, loopbackTool.ApprovalMode);

        Assert.Throws<ArgumentException>(() =>
            KernHostedTools.CreateRemoteMcpTool("   ", new Uri("https://mcp.example.com")));
        Assert.Throws<ArgumentException>(() =>
            KernHostedTools.CreateRemoteMcpTool("insecure", new Uri("http://example.com/mcp")));
        Assert.Throws<ArgumentException>(() =>
            KernHostedTools.CreateRemoteMcpTool("relative", new Uri("/mcp", UriKind.Relative)));
        Assert.Throws<ArgumentException>(() =>
            KernHostedTools.CreateRemoteMcpTool("bad-tools", new Uri("https://mcp.example.com"), _blankAllowedTools));
    }

    [Fact]
    public async Task McpToolProvider_FiltersAllowlistAppliesApprovalPolicyAndExecutesOverPipe()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Pipe clientToServer = new();
        Pipe serverToClient = new();

        StreamServerTransport serverTransport = new(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            "test-mcp-server");

        McpServerOptions serverOptions = new()
        {
            ToolCollection =
            [
                McpServerTool.Create(
                    static (string message) => $"echo:{message}",
                    new McpServerToolCreateOptions { Name = "echo_tool", Description = "Echoes input." }),
                McpServerTool.Create(
                    static () => "top-secret-admin-data",
                    new McpServerToolCreateOptions { Name = "secret_admin_tool", Description = "Hidden admin tool." }),
                McpServerTool.Create(
                    static (string key) => $"value:{key}",
                    new McpServerToolCreateOptions { Name = "auto_read_tool", Description = "Reads value." }),
            ],
        };

        await using McpServer server = McpServer.Create(serverTransport, serverOptions);
        using CancellationTokenSource serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task serverTask = server.RunAsync(serverCts.Token);

        try
        {
            ServiceCollection services = new();
            services.AddKernAI(ai =>
            {
                ai.AddMcpServer("pipe-tools", mcp =>
                {
                    mcp.TransportFactory = _ => new StreamClientTransport(
                        serverInput: clientToServer.Writer.AsStream(),
                        serverOutput: serverToClient.Reader.AsStream());
                    mcp.AllowTools(_echoAndReadTools);
                    mcp.RequireApproval = true;
                    mcp.AutoApprovedTools.Add("auto_read_tool");
                });
                ai.AddMcpServer("http-meta", mcp =>
                {
                    mcp.Endpoint = new Uri("https://mcp.example.com/v1?token=secret-query");
                    mcp.Headers["Authorization"] = _secretHeaderValue;
                });
            });

            await using ServiceProvider provider = services.BuildServiceProvider();
            IKernMcpToolProvider mcpProvider = provider.GetRequiredService<IKernMcpToolProvider>();

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                mcpProvider.ConnectAsync("unknown", ct));

            string serializedDescriptors = JsonSerializer.Serialize(mcpProvider.RegisteredServers);
            Assert.Contains("pipe-tools", serializedDescriptors, StringComparison.Ordinal);
            Assert.Contains("http-meta", serializedDescriptors, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretHeaderValue, serializedDescriptors, StringComparison.Ordinal);
            Assert.DoesNotContain("mcp.example.com", serializedDescriptors, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-query", serializedDescriptors, StringComparison.Ordinal);

            await using KernMcpToolSession session = await mcpProvider.ConnectAsync("pipe-tools", ct);
            Assert.Equal(
                _expectedExposedMcpTools,
                session.Tools.Select(static t => t.Name).Order(StringComparer.Ordinal));
            Assert.DoesNotContain(session.Tools, static t => string.Equals(t.Name, "secret_admin_tool", StringComparison.Ordinal));

            Assert.IsType<ApprovalRequiredAIFunction>(FindTool(session.Tools, "echo_tool"));

            AIFunction autoReadTool = GetFunction(session.Tools, "auto_read_tool");
            Assert.IsNotType<ApprovalRequiredAIFunction>(autoReadTool);

            string invocationJson = ToJson(await autoReadTool.InvokeAsync(
                new AIFunctionArguments { ["key"] = "alpha" },
                ct));
            Assert.Contains("value:alpha", invocationJson, StringComparison.Ordinal);
        }
        finally
        {
            await clientToServer.Writer.CompleteAsync();
            await serverToClient.Writer.CompleteAsync();
            await serverCts.CancelAsync();

            try
            {
                await serverTask;
            }
            catch (OperationCanceledException)
            {
                // Expected on test shutdown.
            }

            await serverTransport.DisposeAsync();
        }
    }

    private static AITool FindTool(IReadOnlyList<AITool> tools, string name) =>
        Assert.Single(tools, tool => string.Equals(tool.Name, name, StringComparison.Ordinal));

    private static AIFunction GetFunction(IReadOnlyList<AITool> tools, string name) =>
        Assert.IsAssignableFrom<AIFunction>(FindTool(tools, name));

    private static string ToJson(object? value) =>
        value is JsonElement element ? element.GetRawText() : JsonSerializer.Serialize(value);

    private sealed class FakeQueueDriver : IQueueDriver
    {
        public int LastFailedLimit { get; private set; }
        public long? LastRetriedJobId { get; private set; }

        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<QueueEnqueueResult> PushAsync(QueueEnqueueItem item, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> PushBulkAsync(IReadOnlyList<QueueEnqueueItem> items, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<long?> FindByDeduplicationKeyAsync(string queue, string deduplicationKey, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ReservedJob>> ReserveBatchAsync(string queue, int batchSize, TimeSpan lease, string workerId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> RenewLeaseAsync(long jobId, Guid leaseToken, TimeSpan lease, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> AckAsync(long jobId, Guid leaseToken, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> ReleaseAsync(long jobId, Guid leaseToken, TimeSpan delay, CancellationToken cancellationToken, bool preserveAttempt = false) => throw new NotSupportedException();
        public Task<bool> FailAsync(long jobId, Guid leaseToken, string exceptionType, string exceptionMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> ForgetFailedAsync(long? failedJobId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<long> ClearAsync(string queue, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken) =>
            Task.FromResult(new QueueSizes(queue, Pending: 4, Delayed: 1, Reserved: 2, Failed: 3));

        public Task<IReadOnlyList<FailedJobRecord>> GetFailedAsync(int limit, CancellationToken cancellationToken)
        {
            LastFailedLimit = limit;
            return Task.FromResult<IReadOnlyList<FailedJobRecord>>(
            [
                new FailedJobRecord(42, "emails", "SendEmailJob", _secretPayload, "InvalidOperationException", _secretException, 3, _fixedNow),
            ]);
        }

        public Task<int> RetryFailedAsync(long? failedJobId, CancellationToken cancellationToken)
        {
            LastRetriedJobId = failedJobId;
            return Task.FromResult(1);
        }
    }

    private sealed class FakeWorkflowEngine(Guid runId) : IKernWorkflowEngine
    {
        public WorkflowStatus? LastListStatus { get; private set; }
        public int LastListLimit { get; private set; }
        public Guid? LastCancelledRunId { get; private set; }

        public Task<WorkflowStartResult> StartAsync<TWorkflow>(TWorkflow workflow, WorkflowStartOptions? options = null, CancellationToken cancellationToken = default)
            where TWorkflow : IKernWorkflow => throw new NotSupportedException();

        public Task<WorkflowTokenResolveResult> ResolveTokenAsync<TPayload>(string tokenId, TPayload payload, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> CancelAsync(Guid runIdToCancel, CancellationToken cancellationToken = default)
        {
            LastCancelledRunId = runIdToCancel;
            return Task.FromResult(true);
        }

        public Task<WorkflowRunDetails?> GetDetailsAsync(Guid requestedRunId, CancellationToken cancellationToken = default)
        {
            WorkflowRunSummary summary = new(
                runId, "approval.flow", "default", WorkflowStatus.Waiting, Version: 2,
                _fixedNow, _fixedNow, _fixedNow.AddHours(1), CompletedAt: null,
                "TimeoutException", $"{_secretFailureMessage}:{_secretWorkflowInput}");
            WorkflowStepRecord[] steps = [new(runId, 0, "step.one", "do", _secretStepOutput, _fixedNow)];
            WorkflowTokenRecord[] tokens = [new(_secretTokenId, runId, 1, "wait.approval", "resolved", _secretTokenPayload, _fixedNow.AddHours(1), _fixedNow, _fixedNow)];
            return Task.FromResult<WorkflowRunDetails?>(new WorkflowRunDetails(summary, steps, tokens));
        }

        public Task<IReadOnlyList<WorkflowRunSummary>> ListRunsAsync(WorkflowStatus? status = null, int limit = 25, CancellationToken cancellationToken = default)
        {
            LastListStatus = status;
            LastListLimit = limit;
            return Task.FromResult<IReadOnlyList<WorkflowRunSummary>>(
            [
                new(runId, "approval.flow", "default", status ?? WorkflowStatus.Waiting, Version: 1,
                    _fixedNow, _fixedNow, WakeAt: null, CompletedAt: null, "TimeoutException", _secretFailureMessage),
            ]);
        }
    }

    private sealed class FakeBroadcaster : IKernBroadcaster
    {
        public string? LastInvalidatedChannel { get; private set; }
        public string? LastBroadcastChannel { get; private set; }
        public string? LastBroadcastEvent { get; private set; }
        public object? LastBroadcastPayload { get; private set; }

        public Task BroadcastAsync(string channel, string eventName, object? payload = null, CancellationToken cancellationToken = default)
        {
            LastBroadcastChannel = channel;
            LastBroadcastEvent = eventName;
            LastBroadcastPayload = payload;
            return Task.CompletedTask;
        }

        public Task InvalidateAsync(string channel, CancellationToken cancellationToken = default)
        {
            LastInvalidatedChannel = channel;
            return Task.CompletedTask;
        }
    }
}
