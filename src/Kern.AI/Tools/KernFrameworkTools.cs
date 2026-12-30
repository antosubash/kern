using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json;
using Kern.Core;
using Kern.Jobs;
using Kern.Jobs.Workflows;
using Kern.Realtime;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.AI.Tools;

public static class KernFrameworkTools
{
    private const int _maxListLimit = 50;

    private static readonly ImmutableArray<KernBuiltInToolDescriptor> _builtInTools =
    [
        new(
            Name: "kern_list_routes",
            Subsystem: "routing",
            IsMutation: false,
            RequiresApprovalByDefault: false,
            Description: "Lists registered HTTP routes with their methods, patterns, and optional names."),
        new(
            Name: "kern_queue_status",
            Subsystem: "queues",
            IsMutation: false,
            RequiresApprovalByDefault: false,
            Description: "Returns pending, delayed, reserved, and failed job counts for a queue."),
        new(
            Name: "kern_queue_failed",
            Subsystem: "queues",
            IsMutation: false,
            RequiresApprovalByDefault: false,
            Description: "Lists failed job metadata without payloads or exception messages."),
        new(
            Name: "kern_queue_retry_failed",
            Subsystem: "queues",
            IsMutation: true,
            RequiresApprovalByDefault: true,
            Description: "Retries one failed job by ID or all failed jobs."),
        new(
            Name: "kern_workflow_list",
            Subsystem: "workflows",
            IsMutation: false,
            RequiresApprovalByDefault: false,
            Description: "Lists durable workflow run metadata with optional status filtering."),
        new(
            Name: "kern_workflow_status",
            Subsystem: "workflows",
            IsMutation: false,
            RequiresApprovalByDefault: false,
            Description: "Returns durable workflow run, step, and wait-token metadata without raw JSON payloads or token IDs."),
        new(
            Name: "kern_workflow_cancel",
            Subsystem: "workflows",
            IsMutation: true,
            RequiresApprovalByDefault: true,
            Description: "Cancels a durable workflow run by ID."),
        new(
            Name: "kern_realtime_channels",
            Subsystem: "realtime",
            IsMutation: false,
            RequiresApprovalByDefault: false,
            Description: "Lists registered realtime channel patterns and anonymity settings."),
        new(
            Name: "kern_realtime_invalidate",
            Subsystem: "realtime",
            IsMutation: true,
            RequiresApprovalByDefault: true,
            Description: "Sends a realtime invalidation signal to a channel."),
        new(
            Name: "kern_realtime_broadcast",
            Subsystem: "realtime",
            IsMutation: true,
            RequiresApprovalByDefault: true,
            Description: "Broadcasts an event and optional JSON payload to a realtime channel."),
    ];

    public static IReadOnlyList<KernBuiltInToolDescriptor> DescribeBuiltInTools() => _builtInTools;

    public static IReadOnlyList<AITool> CreateReadOnly(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return CreateAll(services, new KernFrameworkToolOptions { IncludeMutations = false });
    }

    public static IReadOnlyList<AITool> CreateAll(IServiceProvider services, KernFrameworkToolOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernFrameworkToolOptions effectiveOptions = options ?? new KernFrameworkToolOptions();
        List<AITool> tools = [];

        if (effectiveOptions.IncludeRouting)
        {
            tools.AddRange(CreateRoutingTools(services));
        }

        if (effectiveOptions.IncludeQueues)
        {
            tools.AddRange(CreateQueueTools(
                services,
                effectiveOptions.IncludeMutations,
                effectiveOptions.RequireApprovalForMutations));
        }

        if (effectiveOptions.IncludeWorkflows)
        {
            tools.AddRange(CreateWorkflowTools(
                services,
                effectiveOptions.IncludeMutations,
                effectiveOptions.RequireApprovalForMutations));
        }

        if (effectiveOptions.IncludeRealtime)
        {
            tools.AddRange(CreateRealtimeTools(
                services,
                effectiveOptions.IncludeMutations,
                effectiveOptions.RequireApprovalForMutations));
        }

        return tools.AsReadOnly();
    }

    public static IReadOnlyList<AITool> CreateRoutingTools(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        List<EndpointDataSource> dataSources = [.. services.GetServices<EndpointDataSource>()];
        if (dataSources.Count == 0)
        {
            return [];
        }

        AIFunction listRoutes = AIFunctionFactory.Create(
            RouteSummary[] () =>
            {
                IReadOnlyList<KernRouteDescriptor> routes = KernRouteInspector.GetRoutes(dataSources);
                return [.. routes.Select(static route => new RouteSummary(route.Methods, route.Pattern, route.Name))];
            },
            name: "kern_list_routes",
            description: "Lists registered HTTP routes with their methods, patterns, and optional names.");

        return [listRoutes];
    }

    public static IReadOnlyList<AITool> CreateQueueTools(
        IServiceProvider services,
        bool includeMutations = false,
        bool requireApprovalForMutations = true)
    {
        ArgumentNullException.ThrowIfNull(services);

        IQueueDriver? queueDriver = services.GetService<IQueueDriver>();
        if (queueDriver is null)
        {
            return [];
        }

        List<AITool> tools =
        [
            AIFunctionFactory.Create(
                async Task<QueueSizes> (
                    [Description("Queue name to inspect.")] string queue = "default",
                    CancellationToken cancellationToken = default) =>
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(queue);
                    return await queueDriver.GetSizesAsync(queue.Trim(), cancellationToken);
                },
                name: "kern_queue_status",
                description: "Returns pending, delayed, reserved, and failed job counts for a queue."),
            AIFunctionFactory.Create(
                async Task<FailedJobSummary[]> (
                    [Description("Maximum number of failed jobs to return (1-50).")] int limit = 20,
                    CancellationToken cancellationToken = default) =>
                {
                    int clampedLimit = Math.Clamp(limit, 1, _maxListLimit);
                    IReadOnlyList<FailedJobRecord> failed = await queueDriver.GetFailedAsync(clampedLimit, cancellationToken);

                    // Intentionally omit PayloadJson and ExceptionMessage so secrets or PII cannot leak to models.
                    return
                    [
                        .. failed.Select(static record => new FailedJobSummary(
                            record.Id,
                            record.Queue,
                            record.JobType,
                            record.ExceptionType,
                            record.Attempts,
                            record.FailedAt)),
                    ];
                },
                name: "kern_queue_failed",
                description: "Lists failed job metadata without payloads or exception messages."),
        ];

        if (includeMutations)
        {
            AIFunction retryFailed = AIFunctionFactory.Create(
                async Task<RetryFailedResult> (
                    [Description("Specific failed job ID to retry, or null to retry all failed jobs.")] long? failedJobId = null,
                    CancellationToken cancellationToken = default) =>
                {
                    if (failedJobId is <= 0)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(failedJobId),
                            "Failed job ID must be greater than zero when specified.");
                    }

                    int retried = await queueDriver.RetryFailedAsync(failedJobId, cancellationToken);
                    return new RetryFailedResult(retried);
                },
                name: "kern_queue_retry_failed",
                description: "Retries one failed job by ID or all failed jobs.");

            tools.Add(WrapMutation(retryFailed, requireApprovalForMutations));
        }

        return tools.AsReadOnly();
    }

    public static IReadOnlyList<AITool> CreateWorkflowTools(
        IServiceProvider services,
        bool includeMutations = false,
        bool requireApprovalForMutations = true)
    {
        ArgumentNullException.ThrowIfNull(services);

        IKernWorkflowEngine? workflowEngine = services.GetService<IKernWorkflowEngine>();
        if (workflowEngine is null)
        {
            return [];
        }

        List<AITool> tools =
        [
            AIFunctionFactory.Create(
                async Task<WorkflowRunMetadata[]> (
                    [Description("Optional workflow status name filter.")] string? status = null,
                    [Description("Maximum number of workflow runs to return (1-50).")] int limit = 20,
                    CancellationToken cancellationToken = default) =>
                {
                    WorkflowStatus? parsedStatus = string.IsNullOrWhiteSpace(status)
                        ? null
                        : ParseWorkflowStatus(status, nameof(status));
                    int clampedLimit = Math.Clamp(limit, 1, _maxListLimit);

                    IReadOnlyList<WorkflowRunSummary> runs = await workflowEngine.ListRunsAsync(
                        parsedStatus,
                        clampedLimit,
                        cancellationToken);

                    return [.. runs.Select(ToRunMetadata)];
                },
                name: "kern_workflow_list",
                description: "Lists durable workflow run metadata with optional status filtering."),
            AIFunctionFactory.Create(
                async Task<WorkflowStatusResult?> (
                    [Description("Workflow run ID to inspect.")] Guid runId,
                    CancellationToken cancellationToken = default) =>
                {
                    if (runId == Guid.Empty)
                    {
                        throw new ArgumentException("Workflow run ID cannot be empty.", nameof(runId));
                    }

                    WorkflowRunDetails? details = await workflowEngine.GetDetailsAsync(runId, cancellationToken);
                    if (details is null)
                    {
                        return null;
                    }

                    return new WorkflowStatusResult(
                        ToRunMetadata(details.Run),
                        [
                            .. details.Steps.Select(static step => new WorkflowStepMetadata(
                                step.Sequence,
                                step.StepKey,
                                step.StepKind,
                                HasOutput: step.OutputJson is not null,
                                step.CompletedAt)),
                        ],
                        [
                            .. details.Tokens.Select(static token => new WorkflowTokenMetadata(
                                token.Sequence,
                                token.StepKey,
                                token.Status,
                                HasPayload: token.PayloadJson is not null,
                                token.ExpiresAt,
                                token.CreatedAt,
                                token.ResolvedAt)),
                        ]);
                },
                name: "kern_workflow_status",
                description: "Returns durable workflow run, step, and wait-token metadata without raw JSON payloads or token IDs."),
        ];

        if (includeMutations)
        {
            AIFunction cancelWorkflow = AIFunctionFactory.Create(
                async Task<CancelWorkflowResult> (
                    [Description("Workflow run ID to cancel.")] Guid runId,
                    CancellationToken cancellationToken = default) =>
                {
                    if (runId == Guid.Empty)
                    {
                        throw new ArgumentException("Workflow run ID cannot be empty.", nameof(runId));
                    }

                    bool cancelled = await workflowEngine.CancelAsync(runId, cancellationToken);
                    return new CancelWorkflowResult(runId, cancelled);
                },
                name: "kern_workflow_cancel",
                description: "Cancels a durable workflow run by ID.");

            tools.Add(WrapMutation(cancelWorkflow, requireApprovalForMutations));
        }

        return tools.AsReadOnly();
    }

    public static IReadOnlyList<AITool> CreateRealtimeTools(
        IServiceProvider services,
        bool includeMutations = false,
        bool requireApprovalForMutations = true)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernRealtimeOptions? options = services.GetService<KernRealtimeOptions>();
        IKernBroadcaster? broadcaster = services.GetService<IKernBroadcaster>();
        if (options is null && broadcaster is null)
        {
            return [];
        }

        List<AITool> tools = [];

        if (options is not null)
        {
            tools.Add(AIFunctionFactory.Create(
                RealtimeChannelMetadata[] () =>
                    [.. options.Channels.Select(static channel => new RealtimeChannelMetadata(channel.Pattern, channel.AllowAnonymous))],
                name: "kern_realtime_channels",
                description: "Lists registered realtime channel patterns and anonymity settings."));
        }

        if (includeMutations && broadcaster is not null)
        {
            AIFunction invalidate = AIFunctionFactory.Create(
                async Task<RealtimeInvalidationResult> (
                    [Description("Channel name to invalidate.")] string channel,
                    CancellationToken cancellationToken = default) =>
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(channel);
                    string trimmedChannel = channel.Trim();

                    await broadcaster.InvalidateAsync(trimmedChannel, cancellationToken);
                    return new RealtimeInvalidationResult(trimmedChannel, Invalidated: true);
                },
                name: "kern_realtime_invalidate",
                description: "Sends a realtime invalidation signal to a channel.");

            AIFunction broadcast = AIFunctionFactory.Create(
                async Task<RealtimeBroadcastResult> (
                    [Description("Channel name to broadcast to.")] string channel,
                    [Description("Event name to broadcast.")] string eventName,
                    [Description("Optional JSON payload string.")] string? payloadJson = null,
                    CancellationToken cancellationToken = default) =>
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(channel);
                    ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

                    string trimmedChannel = channel.Trim();
                    string trimmedEvent = eventName.Trim();

                    JsonElement? payload = null;
                    if (payloadJson is not null)
                    {
                        using JsonDocument document = JsonDocument.Parse(payloadJson);
                        payload = document.RootElement.Clone();
                    }

                    await broadcaster.BroadcastAsync(trimmedChannel, trimmedEvent, payload, cancellationToken);
                    return new RealtimeBroadcastResult(trimmedChannel, trimmedEvent, Broadcast: true);
                },
                name: "kern_realtime_broadcast",
                description: "Broadcasts an event and optional JSON payload to a realtime channel.");

            tools.Add(WrapMutation(invalidate, requireApprovalForMutations));
            tools.Add(WrapMutation(broadcast, requireApprovalForMutations));
        }

        return tools.AsReadOnly();
    }

    private static AIFunction WrapMutation(AIFunction function, bool requireApproval) =>
        requireApproval ? new ApprovalRequiredAIFunction(function) : function;

    private static WorkflowStatus ParseWorkflowStatus(string rawStatus, string paramName)
    {
        string trimmed = rawStatus.Trim();

        // Exact name matching rejects numeric strings, flags syntax, and unknown values.
        foreach (WorkflowStatus candidate in Enum.GetValues<WorkflowStatus>())
        {
            if (string.Equals(candidate.ToString(), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        throw new ArgumentException($"Unknown workflow status '{trimmed}'.", paramName);
    }

    private static WorkflowRunMetadata ToRunMetadata(WorkflowRunSummary summary) =>
        new(
            summary.RunId,
            summary.WorkflowName,
            summary.Queue,
            summary.Status.ToString(),
            summary.Version,
            summary.CreatedAt,
            summary.UpdatedAt,
            summary.WakeAt,
            summary.CompletedAt,
            summary.FailureType);

    private sealed record RouteSummary(IReadOnlyList<string> Methods, string Pattern, string? Name);

    private sealed record FailedJobSummary(
        long Id,
        string Queue,
        string JobName,
        string ExceptionType,
        int Attempts,
        DateTimeOffset FailedAt);

    private sealed record RetryFailedResult(int Retried);

    // Intentionally omit FailureMessage, InputJson, OutputJson, PayloadJson, and bearer TokenId.
    private sealed record WorkflowRunMetadata(
        Guid RunId,
        string WorkflowName,
        string Queue,
        string Status,
        int Version,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? WakeAt,
        DateTimeOffset? CompletedAt,
        string? FailureType);

    private sealed record WorkflowStepMetadata(
        int Sequence,
        string StepKey,
        string StepKind,
        bool HasOutput,
        DateTimeOffset CompletedAt);

    private sealed record WorkflowTokenMetadata(
        int Sequence,
        string StepKey,
        string Status,
        bool HasPayload,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ResolvedAt);

    private sealed record WorkflowStatusResult(
        WorkflowRunMetadata Run,
        WorkflowStepMetadata[] Steps,
        WorkflowTokenMetadata[] Tokens);

    private sealed record CancelWorkflowResult(Guid RunId, bool Cancelled);

    private sealed record RealtimeChannelMetadata(string Pattern, bool AllowAnonymous);

    private sealed record RealtimeInvalidationResult(string Channel, bool Invalidated);

    private sealed record RealtimeBroadcastResult(string Channel, string EventName, bool Broadcast);
}
