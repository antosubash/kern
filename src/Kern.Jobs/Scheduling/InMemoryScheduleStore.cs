namespace Kern.Jobs.Scheduling;

public sealed class InMemoryScheduleStore : IScheduleStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public InMemoryScheduleStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task SyncSchedulesAsync(
        IReadOnlyList<ScheduleDefinition> schedules,
        Func<string, DateTimeOffset, DateTimeOffset?> computeNextRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        ArgumentNullException.ThrowIfNull(computeNextRun);
        cancellationToken.ThrowIfCancellationRequested();

        if (schedules.Count == 0)
        {
            return Task.CompletedTask;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            foreach (ScheduleDefinition definition in schedules)
            {
                ArgumentNullException.ThrowIfNull(definition);

                if (_entries.TryGetValue(definition.Name, out Entry? existing))
                {
                    bool scheduleChanged =
                        !string.Equals(existing.CronExpression, definition.CronExpression, StringComparison.Ordinal) ||
                        !string.Equals(existing.TimeZone, definition.TimeZone, StringComparison.Ordinal);

                    existing.CronExpression = definition.CronExpression;
                    existing.TimeZone = definition.TimeZone;
                    existing.JobType = definition.JobType;
                    existing.Queue = definition.Queue;

                    if (scheduleChanged || existing.NextRunAt is null)
                    {
                        existing.NextRunAt = computeNextRun(definition.Name, now);
                    }

                    existing.UpdatedAt = now;
                }
                else
                {
                    _entries[definition.Name] = new Entry
                    {
                        Name = definition.Name,
                        CronExpression = definition.CronExpression,
                        TimeZone = definition.TimeZone,
                        JobType = definition.JobType,
                        Queue = definition.Queue,
                        NextRunAt = computeNextRun(definition.Name, now),
                        LastRunAt = null,
                        LastEnqueuedJobId = null,
                        UpdatedAt = now,
                    };
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ClaimedScheduleSlot>> ClaimDueAsync(
        IReadOnlyList<string> scheduleNames,
        int maxBatchSize,
        Func<string, DateTimeOffset, DateTimeOffset?> computeNextRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduleNames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchSize);
        ArgumentNullException.ThrowIfNull(computeNextRun);
        cancellationToken.ThrowIfCancellationRequested();

        if (scheduleNames.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<ClaimedScheduleSlot>>([]);
        }

        HashSet<string> allowedNames = new(scheduleNames, StringComparer.Ordinal);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            List<Entry> due = [];
            foreach (Entry entry in _entries.Values)
            {
                if (allowedNames.Contains(entry.Name) &&
                    entry.NextRunAt is { } nextRunAt &&
                    nextRunAt <= now)
                {
                    due.Add(entry);
                }
            }

            if (due.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<ClaimedScheduleSlot>>([]);
            }

            due.Sort(static (left, right) =>
            {
                int cmp = Nullable.Compare(left.NextRunAt, right.NextRunAt);
                return cmp != 0 ? cmp : string.CompareOrdinal(left.Name, right.Name);
            });

            int take = Math.Min(maxBatchSize, due.Count);
            List<ClaimedScheduleSlot> claimed = new(take);

            for (int i = 0; i < take; i++)
            {
                Entry entry = due[i];
                DateTimeOffset scheduledFor = entry.NextRunAt!.Value;
                DateTimeOffset? nextRunAt = computeNextRun(entry.Name, now);

                entry.LastRunAt = scheduledFor;
                entry.NextRunAt = nextRunAt;
                entry.UpdatedAt = now;

                claimed.Add(new ClaimedScheduleSlot(entry.Name, scheduledFor, nextRunAt));
            }

            return Task.FromResult<IReadOnlyList<ClaimedScheduleSlot>>(claimed);
        }
    }

    public Task RecordRunAsync(
        string name,
        DateTimeOffset runAt,
        long? jobId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_entries.TryGetValue(name, out Entry? entry))
            {
                if (entry.LastRunAt is null || runAt >= entry.LastRunAt.Value)
                {
                    entry.LastRunAt = runAt;
                }

                entry.LastEnqueuedJobId = jobId;
                entry.UpdatedAt = now;
            }
        }

        return Task.CompletedTask;
    }

    public Task<ScheduleState?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_entries.TryGetValue(name, out Entry? entry) ? ToState(entry) : null);
        }
    }

    public Task<IReadOnlyList<ScheduleState>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            List<ScheduleState> states = new(_entries.Count);
            foreach (Entry entry in _entries.Values)
            {
                states.Add(ToState(entry));
            }

            states.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
            return Task.FromResult<IReadOnlyList<ScheduleState>>(states);
        }
    }

    private static ScheduleState ToState(Entry entry) =>
        new(
            entry.Name,
            entry.CronExpression,
            entry.TimeZone,
            entry.JobType,
            entry.Queue,
            entry.NextRunAt,
            entry.LastRunAt,
            entry.LastEnqueuedJobId,
            entry.UpdatedAt);

    private sealed class Entry
    {
        public required string Name { get; init; }

        public required string CronExpression { get; set; }

        public required string TimeZone { get; set; }

        public required string JobType { get; set; }

        public required string Queue { get; set; }

        public DateTimeOffset? NextRunAt { get; set; }

        public DateTimeOffset? LastRunAt { get; set; }

        public long? LastEnqueuedJobId { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }
    }
}
