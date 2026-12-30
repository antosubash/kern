namespace Kern.Core.Idempotency;

/// <summary>
/// Thread-safe in-memory <see cref="IIdempotencyStore"/> test fake and zero-config local driver.
/// Mirrors PostgreSQL and Redis state transitions, owner-token fencing, and clock-driven expiry.
/// </summary>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, IdempotencyEntry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public InMemoryIdempotencyStore(TimeProvider timeProvider)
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

    public Task<IdempotencyClaimResult> TryClaimAsync(
        string scopeHash,
        string requestHash,
        Guid ownerToken,
        TimeSpan inFlightTimeout,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateRequestHash(requestHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);
        KernIdempotencyValidation.ValidateInFlightTimeout(inFlightTimeout);

        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_entries.TryGetValue(scopeHash, out IdempotencyEntry? existing) && existing.ExpiresAt > now)
            {
                if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    return Task.FromResult(IdempotencyClaimResult.HashMismatch());
                }

                if (existing.Completed)
                {
                    return Task.FromResult(
                        IdempotencyClaimResult.Completed(KernIdempotencyValidation.CloneRecord(existing.Response!)));
                }

                return Task.FromResult(IdempotencyClaimResult.InProgress());
            }

            _entries[scopeHash] = new IdempotencyEntry(
                requestHash,
                ownerToken,
                Completed: false,
                Response: null,
                ExpiresAt: now.Add(inFlightTimeout));

            return Task.FromResult(IdempotencyClaimResult.Claimed(ownerToken));
        }
    }

    public Task<bool> CompleteAsync(
        string scopeHash,
        Guid ownerToken,
        string requestHash,
        IdempotencyRecord response,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);
        KernIdempotencyValidation.ValidateRequestHash(requestHash);
        ArgumentNullException.ThrowIfNull(response);
        KernIdempotencyValidation.ValidateTtl(ttl);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        IdempotencyRecord cloned = KernIdempotencyValidation.CloneRecord(response);

        lock (_gate)
        {
            if (!_entries.TryGetValue(scopeHash, out IdempotencyEntry? existing) ||
                existing.Completed ||
                existing.OwnerToken != ownerToken ||
                !string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal) ||
                existing.ExpiresAt <= now)
            {
                return Task.FromResult(false);
            }

            _entries[scopeHash] = existing with
            {
                Completed = true,
                Response = cloned,
                ExpiresAt = now.Add(ttl),
            };

            return Task.FromResult(true);
        }
    }

    public Task<bool> ReleaseAsync(
        string scopeHash,
        Guid ownerToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);

        lock (_gate)
        {
            if (!_entries.TryGetValue(scopeHash, out IdempotencyEntry? existing) ||
                existing.Completed ||
                existing.OwnerToken != ownerToken)
            {
                return Task.FromResult(false);
            }

            _entries.Remove(scopeHash);
            return Task.FromResult(true);
        }
    }

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        int removed = 0;

        lock (_gate)
        {
            List<string>? expiredKeys = null;
            foreach (KeyValuePair<string, IdempotencyEntry> pair in _entries)
            {
                if (pair.Value.ExpiresAt <= now)
                {
                    expiredKeys ??= [];
                    expiredKeys.Add(pair.Key);
                }
            }

            if (expiredKeys is not null)
            {
                foreach (string key in expiredKeys)
                {
                    if (_entries.Remove(key))
                    {
                        removed++;
                    }
                }
            }
        }

        return Task.FromResult(removed);
    }

    private sealed record IdempotencyEntry(
        string RequestHash,
        Guid OwnerToken,
        bool Completed,
        IdempotencyRecord? Response,
        DateTimeOffset ExpiresAt);
}
