namespace Kern.Jobs;

public sealed record KernJobRegistration(
    string Name,
    Type JobType,
    Type HandlerType,
    KernJobOptions Options);

public sealed record QueueEnqueueItem(
    string Queue,
    string JobType,
    string PayloadJson,
    int MaxAttempts,
    TimeSpan Delay,
    string? DeduplicationKey,
    bool ReplaceExisting = false);

public sealed record QueueEnqueueResult(bool Enqueued, long? JobId);

public sealed record ReservedJob(
    long Id,
    string Queue,
    string JobType,
    string PayloadJson,
    int Attempts,
    int MaxAttempts,
    Guid LeaseToken,
    DateTimeOffset ReservedUntil);

public sealed record QueueSizes(
    string Queue,
    long Pending,
    long Delayed,
    long Reserved,
    long Failed);

public sealed record FailedJobRecord(
    long Id,
    string Queue,
    string JobType,
    string PayloadJson,
    string ExceptionType,
    string ExceptionMessage,
    int Attempts,
    DateTimeOffset FailedAt);
