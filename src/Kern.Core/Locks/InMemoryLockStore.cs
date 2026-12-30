namespace Kern.Core.Locks;

/// <summary>
/// Thread-safe in-memory <see cref="ILockStore"/> test fake and zero-config local driver.
/// Retains per-name fencing counters across releases and expiries so tokens strictly increase forever.
/// </summary>
public sealed class InMemoryLockStore : ILockStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LockEntry> _locks = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public InMemoryLockStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public string DriverName => "memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<LockAcquireResult> TryAcquireAsync(
        string name,
        Guid ownerToken,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateName(name);
        KernLockValidation.ValidateTtl(ttl);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset expiresAt = now.Add(ttl);

        lock (_gate)
        {
            if (_locks.TryGetValue(name, out LockEntry? existing))
            {
                if (existing.ExpiresAt > now)
                {
                    return Task.FromResult(new LockAcquireResult(false, 0, DateTimeOffset.MinValue));
                }

                long nextToken = existing.FencingToken + 1;
                _locks[name] = new LockEntry(ownerToken, nextToken, now, expiresAt);
                return Task.FromResult(new LockAcquireResult(true, nextToken, expiresAt));
            }

            _locks[name] = new LockEntry(ownerToken, 1, now, expiresAt);
            return Task.FromResult(new LockAcquireResult(true, 1, expiresAt));
        }
    }

    public Task<LockAcquireResult> RenewAsync(
        string name,
        Guid ownerToken,
        long fencingToken,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateName(name);
        KernLockValidation.ValidateTtl(ttl);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset expiresAt = now.Add(ttl);

        lock (_gate)
        {
            if (!_locks.TryGetValue(name, out LockEntry? existing) ||
                existing.OwnerToken != ownerToken ||
                existing.FencingToken != fencingToken ||
                existing.ExpiresAt <= now)
            {
                return Task.FromResult(new LockAcquireResult(false, 0, DateTimeOffset.MinValue));
            }

            _locks[name] = existing with { ExpiresAt = expiresAt };
            return Task.FromResult(new LockAcquireResult(true, fencingToken, expiresAt));
        }
    }

    public Task<bool> ReleaseAsync(
        string name,
        Guid ownerToken,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateName(name);

        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_locks.TryGetValue(name, out LockEntry? existing) ||
                existing.OwnerToken != ownerToken ||
                existing.FencingToken != fencingToken ||
                existing.ExpiresAt <= now)
            {
                return Task.FromResult(false);
            }

            // Retain the entry with UnixEpoch expiry so FencingToken remains strictly monotonic.
            _locks[name] = existing with { ExpiresAt = DateTimeOffset.UnixEpoch };
            return Task.FromResult(true);
        }
    }

    public Task<bool> ForceReleaseAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateName(name);

        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_locks.TryGetValue(name, out LockEntry? existing) || existing.ExpiresAt <= now)
            {
                return Task.FromResult(false);
            }

            // Retain the entry with UnixEpoch expiry so FencingToken remains strictly monotonic.
            _locks[name] = existing with { ExpiresAt = DateTimeOffset.UnixEpoch };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<LockSummary>> ListActiveAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateLimit(limit);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<LockSummary> results;

        lock (_gate)
        {
            results =
            [
                .. _locks
                    .Where(pair => pair.Value.ExpiresAt > now)
                    .OrderByDescending(static pair => pair.Value.ExpiresAt)
                    .ThenByDescending(static pair => pair.Value.FencingToken)
                    .Take(limit)
                    .Select(static pair => new LockSummary(
                        KernLockValidation.ComputeNameHash(pair.Key),
                        pair.Value.OwnerToken,
                        pair.Value.FencingToken,
                        pair.Value.AcquiredAt,
                        pair.Value.ExpiresAt)),
            ];
        }

        return Task.FromResult<IReadOnlyList<LockSummary>>(results);
    }

    private sealed record LockEntry(
        Guid OwnerToken,
        long FencingToken,
        DateTimeOffset AcquiredAt,
        DateTimeOffset ExpiresAt);
}
