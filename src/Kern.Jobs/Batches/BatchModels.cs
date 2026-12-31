namespace Kern.Jobs.Batches;

public enum JobBatchMode
{
    Batch = 0,
    Chain = 1,
}

public enum JobBatchStatus
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4,
}

public enum JobBatchItemStatus
{
    Pending = 0,
    Dispatched = 1,
    Completed = 2,
    Failed = 3,
    Skipped = 4,
}

public sealed record JobBatchItemSpec(
    string Queue,
    string JobType,
    string PayloadJson,
    int MaxAttempts);

public sealed record JobBatchCallbackSpec(
    string Queue,
    string JobType,
    string PayloadJson,
    int MaxAttempts);

public sealed record CreateBatchRequest(
    Guid Id,
    string Name,
    JobBatchMode Mode,
    bool AllowFailures,
    IReadOnlyList<JobBatchItemSpec> Items,
    JobBatchCallbackSpec? ThenCallback,
    JobBatchCallbackSpec? CatchCallback,
    JobBatchCallbackSpec? FinallyCallback);

public sealed record JobBatchItemRecord(
    Guid BatchId,
    int Sequence,
    string Queue,
    string JobType,
    string PayloadJson,
    int MaxAttempts,
    JobBatchItemStatus Status,
    long? QueueJobId,
    string? FailureType,
    string? FailureMessage,
    DateTimeOffset? CompletedAt);

public sealed record JobBatchRecord(
    Guid Id,
    string Name,
    JobBatchMode Mode,
    JobBatchStatus Status,
    bool AllowFailures,
    int TotalJobs,
    int PendingJobs,
    int CompletedJobs,
    int FailedJobs,
    JobBatchCallbackSpec? ThenCallback,
    JobBatchCallbackSpec? CatchCallback,
    JobBatchCallbackSpec? FinallyCallback,
    bool ThenDispatched,
    bool CatchDispatched,
    bool FinallyDispatched,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? CancelledAt)
{
    public JobBatchProgress ToProgress()
    {
        int processed = CompletedJobs + FailedJobs;
        int percent = TotalJobs <= 0 ? 100 : (int)Math.Clamp(processed * 100L / TotalJobs, 0L, 100L);
        bool finished = Status is JobBatchStatus.Completed or JobBatchStatus.Failed or JobBatchStatus.Cancelled;

        return new JobBatchProgress(
            Id,
            Name,
            Mode,
            Status,
            TotalJobs,
            PendingJobs,
            CompletedJobs,
            FailedJobs,
            percent,
            finished,
            Status == JobBatchStatus.Cancelled,
            CreatedAt,
            FinishedAt);
    }
}

public sealed record JobBatchProgress(
    Guid BatchId,
    string Name,
    JobBatchMode Mode,
    JobBatchStatus Status,
    int TotalJobs,
    int PendingJobs,
    int CompletedJobs,
    int FailedJobs,
    int ProgressPercent,
    bool IsFinished,
    bool IsCancelled,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt);

/// <summary>
/// Redacted summary projection of a durable batch or chain without job payloads or failure messages (Rule 14).
/// </summary>
public sealed record JobBatchSummary(
    Guid BatchId,
    string Name,
    JobBatchMode Mode,
    JobBatchStatus Status,
    bool AllowFailures,
    int TotalJobs,
    int PendingJobs,
    int CompletedJobs,
    int FailedJobs,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt);

public sealed record BatchTransitionResult(
    bool Applied,
    JobBatchStatus Status,
    JobBatchItemRecord? NextChainItem,
    JobBatchCallbackSpec? ThenCallback,
    JobBatchCallbackSpec? CatchCallback,
    JobBatchCallbackSpec? FinallyCallback,
    bool BatchFinished);

internal static class JobBatchMappings
{
    public static string ToDbString(this JobBatchMode mode) => mode switch
    {
        JobBatchMode.Batch => "batch",
        JobBatchMode.Chain => "chain",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), $"Unsupported batch mode '{mode}'."),
    };

    public static JobBatchMode ParseMode(string value) => value switch
    {
        "batch" => JobBatchMode.Batch,
        "chain" => JobBatchMode.Chain,
        _ => throw new InvalidOperationException($"Unknown batch mode '{value}'."),
    };

    public static string ToDbString(this JobBatchStatus status) => status switch
    {
        JobBatchStatus.Pending => "pending",
        JobBatchStatus.Running => "running",
        JobBatchStatus.Completed => "completed",
        JobBatchStatus.Failed => "failed",
        JobBatchStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), $"Unsupported batch status '{status}'."),
    };

    public static JobBatchStatus ParseStatus(string value) => value switch
    {
        "pending" => JobBatchStatus.Pending,
        "running" => JobBatchStatus.Running,
        "completed" => JobBatchStatus.Completed,
        "failed" => JobBatchStatus.Failed,
        "cancelled" => JobBatchStatus.Cancelled,
        _ => throw new InvalidOperationException($"Unknown batch status '{value}'."),
    };

    public static string ToDbString(this JobBatchItemStatus status) => status switch
    {
        JobBatchItemStatus.Pending => "pending",
        JobBatchItemStatus.Dispatched => "dispatched",
        JobBatchItemStatus.Completed => "completed",
        JobBatchItemStatus.Failed => "failed",
        JobBatchItemStatus.Skipped => "skipped",
        _ => throw new ArgumentOutOfRangeException(nameof(status), $"Unsupported batch item status '{status}'."),
    };

    public static JobBatchItemStatus ParseItemStatus(string value) => value switch
    {
        "pending" => JobBatchItemStatus.Pending,
        "dispatched" => JobBatchItemStatus.Dispatched,
        "completed" => JobBatchItemStatus.Completed,
        "failed" => JobBatchItemStatus.Failed,
        "skipped" => JobBatchItemStatus.Skipped,
        _ => throw new InvalidOperationException($"Unknown batch item status '{value}'."),
    };
}
