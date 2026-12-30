using Kern.Jobs.Workflows;
using Kern.Playground.Services;
using Kern.Realtime;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;

namespace Kern.Playground.Workflows;

public sealed partial class TaskApprovalWorkflowHandler : IKernWorkflowHandler<TaskApprovalWorkflow>
{
    private readonly ITaskRepository _repository;
    private readonly ITaskAuditLog _auditLog;
    private readonly IKernBroadcaster _broadcaster;
    private readonly HybridCache _cache;
    private readonly ILogger<TaskApprovalWorkflowHandler> _logger;

    public TaskApprovalWorkflowHandler(
        ITaskRepository repository,
        ITaskAuditLog auditLog,
        IKernBroadcaster broadcaster,
        HybridCache cache,
        ILogger<TaskApprovalWorkflowHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(auditLog);
        ArgumentNullException.ThrowIfNull(broadcaster);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(logger);

        _repository = repository;
        _auditLog = auditLog;
        _broadcaster = broadcaster;
        _cache = cache;
        _logger = logger;
    }

    public async Task ExecuteAsync(
        WorkflowRun run,
        TaskApprovalWorkflow workflow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(workflow);

        TaskApprovalSubmission submission = await run.StepAsync(
            "record.submission",
            async ct =>
            {
                await _auditLog.RecordAsync(
                    workflow.TaskId,
                    $"Approval requested for {workflow.TaskTitle}",
                    ct);

                return new TaskApprovalSubmission(workflow.TaskId, workflow.TaskTitle, "awaiting-approval");
            },
            cancellationToken);

        TaskApprovalDecision decision = await run.WaitForAsync<TaskApprovalDecision>(
            "await.approval",
            new WorkflowWaitOptions { Timeout = TimeSpan.FromHours(24) },
            cancellationToken);

        await run.DoAsync(
            "apply.decision",
            async ct =>
            {
                if (decision.Approved)
                {
                    _ = await _repository.ToggleAsync(submission.TaskId, ct);
                    await TaskStatsCache.InvalidateAsync(_cache, ct);
                }

                string summary = decision.Approved
                    ? $"Approved task {submission.TaskId}"
                    : $"Rejected task {submission.TaskId}";

                await _auditLog.RecordAsync(submission.TaskId, summary, ct);
                await _broadcaster.InvalidateAsync("tasks", ct);
            },
            cancellationToken);

        LogApprovalDecision(_logger, submission.TaskId, decision.Approved);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Applied approval decision for task {TaskId} (Approved={Approved}).")]
    private static partial void LogApprovalDecision(ILogger logger, int taskId, bool approved);
}
