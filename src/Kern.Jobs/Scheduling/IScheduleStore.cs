namespace Kern.Jobs.Scheduling;

public interface IScheduleStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task SyncSchedulesAsync(
        IReadOnlyList<ScheduleDefinition> schedules,
        Func<string, DateTimeOffset, DateTimeOffset?> computeNextRun,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ClaimedScheduleSlot>> ClaimDueAsync(
        IReadOnlyList<string> scheduleNames,
        int maxBatchSize,
        Func<string, DateTimeOffset, DateTimeOffset?> computeNextRun,
        CancellationToken cancellationToken = default);

    Task RecordRunAsync(
        string name,
        DateTimeOffset runAt,
        long? jobId,
        CancellationToken cancellationToken = default);

    Task<ScheduleState?> GetAsync(
        string name,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScheduleState>> ListAsync(
        CancellationToken cancellationToken = default);
}
