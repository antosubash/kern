namespace Kern.Jobs.Drivers;

public sealed class InMemoryQueueDriver : IQueueDriver
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<long, Entry> _entries = [];
    private readonly Dictionary<(string Queue, string Key), long> _dedupKeys = [];
    private readonly Dictionary<long, FailedEntry> _failed = [];
    private long _nextId;
    private long _nextFailedId;

    public InMemoryQueueDriver(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<QueueEnqueueResult> PushAsync(QueueEnqueueItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            QueueEnqueueResult result = PushCore(item, _timeProvider.GetUtcNow());
            return Task.FromResult(result);
        }
    }

    public Task<int> PushBulkAsync(IReadOnlyList<QueueEnqueueItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            int enqueued = 0;

            foreach (QueueEnqueueItem item in items)
            {
                ArgumentNullException.ThrowIfNull(item);
                if (PushCore(item, now).Enqueued)
                {
                    enqueued++;
                }
            }

            return Task.FromResult(enqueued);
        }
    }

    public Task<long?> FindByDeduplicationKeyAsync(
        string queue,
        string deduplicationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        KernJobsValidator.ValidateKey(deduplicationKey, nameof(deduplicationKey));
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return _dedupKeys.TryGetValue((queue, deduplicationKey), out long jobId)
                ? Task.FromResult<long?>(jobId)
                : Task.FromResult<long?>(null);
        }
    }

    public Task<IReadOnlyList<ReservedJob>> ReserveBatchAsync(
        string queue,
        int batchSize,
        TimeSpan lease,
        string workerId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<Entry> candidates =
            [
                .. _entries.Values
                    .Where(entry => string.Equals(entry.Queue, queue, StringComparison.Ordinal)
                        && entry.LeaseToken is null
                        && entry.AvailableAt <= now)
                    .OrderBy(static entry => entry.AvailableAt)
                    .ThenBy(static entry => entry.Id)
                    .Take(batchSize)
            ];

            List<ReservedJob> reserved = new(candidates.Count);
            DateTimeOffset reservedUntil = now + lease;

            foreach (Entry entry in candidates)
            {
                Guid leaseToken = Guid.NewGuid();
                entry.Attempts++;
                entry.LeaseToken = leaseToken;
                entry.ReservedUntil = reservedUntil;
                entry.ReservedBy = workerId;

                reserved.Add(new ReservedJob(
                    entry.Id,
                    entry.Queue,
                    entry.JobType,
                    entry.PayloadJson,
                    entry.Attempts,
                    entry.MaxAttempts,
                    leaseToken,
                    reservedUntil));
            }

            return Task.FromResult<IReadOnlyList<ReservedJob>>(reserved);
        }
    }

    public Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            int reaped = 0;

            foreach (Entry entry in _entries.Values)
            {
                if (entry.ReservedUntil is { } until && until <= now)
                {
                    entry.LeaseToken = null;
                    entry.ReservedUntil = null;
                    entry.ReservedBy = null;
                    reaped++;
                }
            }

            return Task.FromResult(reaped);
        }
    }

    public Task<bool> RenewLeaseAsync(long jobId, Guid leaseToken, TimeSpan lease, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(jobId, out Entry? entry) || entry.LeaseToken != leaseToken)
            {
                return Task.FromResult(false);
            }

            entry.ReservedUntil = _timeProvider.GetUtcNow() + lease;
            return Task.FromResult(true);
        }
    }

    public Task<bool> AckAsync(long jobId, Guid leaseToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(jobId, out Entry? entry) || entry.LeaseToken != leaseToken)
            {
                return Task.FromResult(false);
            }

            _entries.Remove(jobId);
            ReleaseDedupKey(entry);
            return Task.FromResult(true);
        }
    }

    public Task<bool> ReleaseAsync(
        long jobId,
        Guid leaseToken,
        TimeSpan delay,
        CancellationToken cancellationToken,
        bool preserveAttempt = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(jobId, out Entry? entry) || entry.LeaseToken != leaseToken)
            {
                return Task.FromResult(false);
            }

            entry.LeaseToken = null;
            entry.ReservedUntil = null;
            entry.ReservedBy = null;
            entry.AvailableAt = _timeProvider.GetUtcNow() + delay;
            if (preserveAttempt && entry.Attempts > 0)
            {
                entry.Attempts--;
            }

            return Task.FromResult(true);
        }
    }

    public Task<bool> FailAsync(
        long jobId,
        Guid leaseToken,
        string exceptionType,
        string exceptionMessage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exceptionType);
        ArgumentNullException.ThrowIfNull(exceptionMessage);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(jobId, out Entry? entry) || entry.LeaseToken != leaseToken)
            {
                return Task.FromResult(false);
            }

            _entries.Remove(jobId);
            ReleaseDedupKey(entry);

            long failedId = ++_nextFailedId;
            FailedJobRecord record = new(
                failedId,
                entry.Queue,
                entry.JobType,
                entry.PayloadJson,
                exceptionType,
                exceptionMessage,
                entry.Attempts,
                _timeProvider.GetUtcNow());

            _failed.Add(failedId, new FailedEntry(record, entry.MaxAttempts));
            return Task.FromResult(true);
        }
    }

    public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            long pending = 0;
            long delayed = 0;
            long reserved = 0;

            foreach (Entry entry in _entries.Values)
            {
                if (!string.Equals(entry.Queue, queue, StringComparison.Ordinal))
                {
                    continue;
                }

                if (entry.LeaseToken is not null)
                {
                    reserved++;
                }
                else if (entry.AvailableAt <= now)
                {
                    pending++;
                }
                else
                {
                    delayed++;
                }
            }

            long failed = _failed.Values.LongCount(
                item => string.Equals(item.Record.Queue, queue, StringComparison.Ordinal));

            return Task.FromResult(new QueueSizes(queue, pending, delayed, reserved, failed));
        }
    }

    public Task<IReadOnlyList<FailedJobRecord>> GetFailedAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            List<FailedJobRecord> records =
            [
                .. _failed.Values
                    .Select(static item => item.Record)
                    .OrderByDescending(static record => record.FailedAt)
                    .ThenByDescending(static record => record.Id)
                    .Take(limit)
            ];

            return Task.FromResult<IReadOnlyList<FailedJobRecord>>(records);
        }
    }

    public Task<int> RetryFailedAsync(long? failedJobId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (failedJobId is { } id)
            {
                if (!_failed.Remove(id, out FailedEntry? entry))
                {
                    return Task.FromResult(0);
                }

                RequeueFailed(entry, now);
                return Task.FromResult(1);
            }

            if (_failed.Count == 0)
            {
                return Task.FromResult(0);
            }

            List<FailedEntry> all = [.. _failed.Values.OrderBy(static item => item.Record.Id)];
            _failed.Clear();

            foreach (FailedEntry entry in all)
            {
                RequeueFailed(entry, now);
            }

            return Task.FromResult(all.Count);
        }
    }

    public Task<int> ForgetFailedAsync(long? failedJobId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (failedJobId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(failedJobId), "Failed job ID must be greater than zero.");
        }

        lock (_gate)
        {
            if (failedJobId is { } id)
            {
                return Task.FromResult(_failed.Remove(id) ? 1 : 0);
            }

            int count = _failed.Count;
            _failed.Clear();
            return Task.FromResult(count);
        }
    }

    public Task<long> ClearAsync(string queue, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            List<long> toRemove = [];
            foreach ((long id, Entry entry) in _entries)
            {
                if (string.Equals(entry.Queue, queue, StringComparison.Ordinal))
                {
                    toRemove.Add(id);
                }
            }

            foreach (long id in toRemove)
            {
                Entry entry = _entries[id];
                _entries.Remove(id);
                ReleaseDedupKey(entry);
            }

            return Task.FromResult((long)toRemove.Count);
        }
    }

    private QueueEnqueueResult PushCore(QueueEnqueueItem item, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Queue);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.JobType);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.PayloadJson);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(item.MaxAttempts, 0);

        if (item.DeduplicationKey is not null)
        {
            KernJobsValidator.ValidateKey(item.DeduplicationKey, nameof(item.DeduplicationKey));
            if (_dedupKeys.TryGetValue((item.Queue, item.DeduplicationKey), out long existingId))
            {
                if (item.ReplaceExisting
                    && _entries.TryGetValue(existingId, out Entry? existing)
                    && existing.LeaseToken is null)
                {
                    existing.JobType = item.JobType;
                    existing.PayloadJson = item.PayloadJson;
                    existing.MaxAttempts = item.MaxAttempts;
                    existing.AvailableAt = now + item.Delay;
                    return new QueueEnqueueResult(true, existingId);
                }

                return new QueueEnqueueResult(false, null);
            }
        }

        long id = ++_nextId;
        if (item.DeduplicationKey is not null)
        {
            _dedupKeys.Add((item.Queue, item.DeduplicationKey), id);
        }

        Entry entry = new(
            id,
            item.Queue,
            item.JobType,
            item.PayloadJson,
            item.MaxAttempts,
            now + item.Delay,
            item.DeduplicationKey);

        _entries.Add(id, entry);
        return new QueueEnqueueResult(true, id);
    }

    private void RequeueFailed(FailedEntry failedEntry, DateTimeOffset now)
    {
        long id = ++_nextId;
        Entry entry = new(
            id,
            failedEntry.Record.Queue,
            failedEntry.Record.JobType,
            failedEntry.Record.PayloadJson,
            failedEntry.MaxAttempts,
            now,
            deduplicationKey: null);

        _entries.Add(id, entry);
    }

    private void ReleaseDedupKey(Entry entry)
    {
        if (entry.DeduplicationKey is not null)
        {
            _dedupKeys.Remove((entry.Queue, entry.DeduplicationKey));
        }
    }

    private sealed class Entry(
        long id,
        string queue,
        string jobType,
        string payloadJson,
        int maxAttempts,
        DateTimeOffset availableAt,
        string? deduplicationKey)
    {
        public long Id { get; } = id;

        public string Queue { get; } = queue;

        public string JobType { get; set; } = jobType;

        public string PayloadJson { get; set; } = payloadJson;

        public int MaxAttempts { get; set; } = maxAttempts;

        public string? DeduplicationKey { get; } = deduplicationKey;

        public int Attempts { get; set; }

        public DateTimeOffset AvailableAt { get; set; } = availableAt;

        public Guid? LeaseToken { get; set; }

        public DateTimeOffset? ReservedUntil { get; set; }

        public string? ReservedBy { get; set; }
    }

    private sealed record FailedEntry(FailedJobRecord Record, int MaxAttempts);
}
