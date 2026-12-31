namespace Kern.Auth.Stores;

public sealed class InMemoryPasskeyChallengeStore : IPasskeyChallengeStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PasskeyChallengeRecord> _challenges = new(StringComparer.Ordinal);

    public InMemoryPasskeyChallengeStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task CreateAsync(
        Guid challengeId,
        string challengeHash,
        string purpose,
        string? userId,
        string stateJson,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        if (challengeId == Guid.Empty)
        {
            throw new ArgumentException("Challenge ID must not be empty.", nameof(challengeId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(challengeHash);
        KernPasskeyManager.ValidatePurpose(purpose);
        if (userId is not null)
        {
            KernApiTokenManager.ValidateUserId(userId);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(stateJson);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_challenges.ContainsKey(challengeHash))
            {
                throw new InvalidOperationException("A passkey challenge with the same hash already exists.");
            }

            _challenges[challengeHash] = new PasskeyChallengeRecord(
                challengeId,
                purpose,
                userId,
                stateJson,
                CreatedAt: _timeProvider.GetUtcNow(),
                ExpiresAt: expiresAt,
                ConsumedAt: null);
        }

        return Task.CompletedTask;
    }

    public Task<PasskeyChallengeRecord?> ConsumeAsync(
        string challengeHash,
        string purpose,
        string? expectedUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(challengeHash);
        KernPasskeyManager.ValidatePurpose(purpose);
        if (expectedUserId is not null)
        {
            KernApiTokenManager.ValidateUserId(expectedUserId);
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_challenges.TryGetValue(challengeHash, out PasskeyChallengeRecord? record))
            {
                return Task.FromResult<PasskeyChallengeRecord?>(null);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (record.ConsumedAt is not null
                || record.ExpiresAt <= now
                || !string.Equals(record.Purpose, purpose, StringComparison.Ordinal))
            {
                return Task.FromResult<PasskeyChallengeRecord?>(null);
            }

            if (record.UserId is not null
                && !string.Equals(record.UserId, expectedUserId, StringComparison.Ordinal))
            {
                return Task.FromResult<PasskeyChallengeRecord?>(null);
            }

            PasskeyChallengeRecord consumed = record with { ConsumedAt = now };
            _challenges[challengeHash] = consumed;
            return Task.FromResult<PasskeyChallengeRecord?>(consumed);
        }
    }

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<string> toRemove = [];

            foreach (KeyValuePair<string, PasskeyChallengeRecord> entry in _challenges)
            {
                if (entry.Value.ConsumedAt is not null || entry.Value.ExpiresAt <= now)
                {
                    toRemove.Add(entry.Key);
                }
            }

            foreach (string key in toRemove)
            {
                _ = _challenges.Remove(key);
            }

            return Task.FromResult(toRemove.Count);
        }
    }
}
