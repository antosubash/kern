namespace Kern.Jobs.Workflows;

public enum WorkflowStatus
{
    Pending,
    Running,
    Sleeping,
    Waiting,
    Completed,
    Failed,
    Cancelled,
}

public sealed record WorkflowStartOptions
{
    public string? Queue { get; init; }

    public string? DeduplicationKey { get; init; }
}

public sealed record WorkflowWaitOptions
{
    public TimeSpan? Timeout { get; init; }

    public string? TokenId { get; init; }

    public Func<string, CancellationToken, Task>? OnTokenCreated { get; init; }
}

public sealed record WorkflowStartResult(bool Created, Guid RunId);

public sealed record WorkflowRunSummary(
    Guid RunId,
    string WorkflowName,
    string Queue,
    WorkflowStatus Status,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? WakeAt,
    DateTimeOffset? CompletedAt,
    string? FailureType,
    string? FailureMessage);

public sealed record WorkflowStepRecord(
    Guid RunId,
    int Sequence,
    string StepKey,
    string StepKind,
    string? OutputJson,
    DateTimeOffset CompletedAt);

public sealed record WorkflowTokenRecord(
    string TokenId,
    Guid RunId,
    int Sequence,
    string StepKey,
    string Status,
    string? PayloadJson,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ResolvedAt);

public sealed record WorkflowRunDetails(
    WorkflowRunSummary Run,
    IReadOnlyList<WorkflowStepRecord> Steps,
    IReadOnlyList<WorkflowTokenRecord> Tokens);

public sealed record WorkflowTokenResolveResult(
    bool Resolved,
    Guid? RunId,
    string? FailureReason);

public sealed record LeasedWorkflowRun(
    Guid RunId,
    string WorkflowName,
    string Queue,
    string InputJson,
    int Version,
    Guid LeaseToken,
    DateTimeOffset LeaseUntil,
    DateTimeOffset StoreNow,
    IReadOnlyList<WorkflowStepRecord> Steps,
    IReadOnlyList<WorkflowTokenRecord> Tokens);

public sealed record WorkflowCreateRequest(
    Guid RunId,
    string WorkflowName,
    string Queue,
    string InputJson,
    int MaxAttempts,
    string? DeduplicationKey);

public sealed record WorkflowFailureOutcome(
    bool LeaseValid,
    bool Terminal,
    int FailureCount);

public sealed record WorkflowSleepSuspendResult(
    bool LeaseValid,
    DateTimeOffset WakeAt);

public sealed record WorkflowWaitSuspendResult(
    bool LeaseValid,
    string TokenId,
    DateTimeOffset? ExpiresAt);
