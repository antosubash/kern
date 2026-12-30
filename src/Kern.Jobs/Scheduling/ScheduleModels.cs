namespace Kern.Jobs.Scheduling;

public sealed record ScheduleDefinition(
    string Name,
    string CronExpression,
    string TimeZone,
    string JobType,
    string Queue);

public sealed record ScheduleState(
    string Name,
    string CronExpression,
    string TimeZone,
    string JobType,
    string Queue,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastRunAt,
    long? LastEnqueuedJobId,
    DateTimeOffset UpdatedAt);

public sealed record ClaimedScheduleSlot(
    string Name,
    DateTimeOffset ScheduledFor,
    DateTimeOffset? NextRunAt);

public sealed record ScheduleTriggerResult(
    string Name,
    bool Enqueued,
    long? JobId,
    DateTimeOffset TriggeredAt,
    DateTimeOffset? NextRunAt);
