namespace Kern.Jobs.Workflows;

public interface IWorkflowStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken);

    Task<WorkflowStartResult> CreateRunAsync(WorkflowCreateRequest request, CancellationToken cancellationToken);

    Task<LeasedWorkflowRun?> TryAcquireRunLeaseAsync(
        Guid runId,
        string workerId,
        TimeSpan lease,
        CancellationToken cancellationToken);

    Task<bool> RenewRunLeaseAsync(
        Guid runId,
        Guid leaseToken,
        TimeSpan lease,
        CancellationToken cancellationToken);

    Task<bool> AppendStepAsync(
        Guid runId,
        Guid leaseToken,
        int sequence,
        string stepKey,
        string stepKind,
        string? outputJson,
        CancellationToken cancellationToken);

    Task<WorkflowSleepSuspendResult> SuspendForSleepAsync(
        Guid runId,
        Guid leaseToken,
        int sequence,
        string stepKey,
        TimeSpan? relativeDelay,
        DateTimeOffset? absoluteWakeAt,
        bool stepAlreadyRecorded,
        CancellationToken cancellationToken);

    Task<WorkflowWaitSuspendResult> SuspendForWaitAsync(
        Guid runId,
        Guid leaseToken,
        int sequence,
        string stepKey,
        string tokenId,
        TimeSpan? timeout,
        bool stepAlreadyRecorded,
        CancellationToken cancellationToken);

    Task<bool> MarkTokenExpiredAsync(
        Guid runId,
        Guid leaseToken,
        string tokenId,
        CancellationToken cancellationToken);

    Task<bool> CompleteRunAsync(Guid runId, Guid leaseToken, CancellationToken cancellationToken);

    Task<bool> FailRunPermanentlyAsync(
        Guid runId,
        Guid leaseToken,
        string failureType,
        string failureMessage,
        CancellationToken cancellationToken);

    Task<WorkflowFailureOutcome> RecordFailureOrRetryAsync(
        Guid runId,
        Guid leaseToken,
        string failureType,
        string failureMessage,
        int maxAttempts,
        CancellationToken cancellationToken);

    Task<WorkflowTokenResolveResult> ResolveTokenAsync(
        string tokenId,
        string payloadJson,
        CancellationToken cancellationToken);

    Task<bool> CancelRunAsync(Guid runId, CancellationToken cancellationToken);

    Task<WorkflowRunDetails?> GetDetailsAsync(Guid runId, CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkflowRunSummary>> ListRunsAsync(
        WorkflowStatus? status,
        int limit,
        CancellationToken cancellationToken);
}
