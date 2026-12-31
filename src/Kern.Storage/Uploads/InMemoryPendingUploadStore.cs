using System.Collections.Concurrent;

namespace Kern.Storage.Uploads;

/// <summary>
/// Thread-safe, in-memory <see cref="IPendingUploadStore"/> fake for deterministic unit and integration tests.
/// </summary>
public sealed class InMemoryPendingUploadStore : IPendingUploadStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<Guid, PendingUploadRecord> _records = new();

    public InMemoryPendingUploadStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task CreateAsync(PendingUploadRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_records.TryAdd(record.UploadId, record))
        {
            throw new InvalidOperationException($"A pending upload with ID '{record.UploadId:D}' already exists.");
        }

        return Task.CompletedTask;
    }

    public Task<PendingUploadRecord?> GetAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _records.TryGetValue(uploadId, out PendingUploadRecord? record);
        return Task.FromResult(record);
    }

    public Task<bool> TryConfirmAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_records.TryGetValue(uploadId, out PendingUploadRecord? existing))
            {
                return Task.FromResult(false);
            }

            if (existing.Status != PendingUploadStatus.Pending || existing.ExpiresAt <= now)
            {
                return Task.FromResult(false);
            }

            _records[uploadId] = existing with
            {
                Status = PendingUploadStatus.Confirmed,
                ConfirmedAt = now,
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryRejectAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_records.TryGetValue(uploadId, out PendingUploadRecord? existing))
            {
                return Task.FromResult(false);
            }

            if (existing.Status != PendingUploadStatus.Pending)
            {
                return Task.FromResult(false);
            }

            _records[uploadId] = existing with
            {
                Status = PendingUploadStatus.Rejected,
            };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<PendingUploadRecord>> ClaimExpiredAsync(int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<PendingUploadRecord> claimed = [];

        lock (_gate)
        {
            foreach (PendingUploadRecord candidate in _records.Values
                .Where(record => record.Status == PendingUploadStatus.Pending && record.ExpiresAt <= now)
                .OrderBy(static record => record.ExpiresAt)
                .ThenBy(static record => record.UploadId)
                .Take(limit)
                .ToArray())
            {
                PendingUploadRecord expired = candidate with { Status = PendingUploadStatus.Expired };
                _records[candidate.UploadId] = expired;
                claimed.Add(expired);
            }
        }

        return Task.FromResult<IReadOnlyList<PendingUploadRecord>>(claimed);
    }
}
