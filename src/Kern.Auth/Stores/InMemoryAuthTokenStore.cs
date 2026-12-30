namespace Kern.Auth.Stores;

public sealed class InMemoryAuthTokenStore : IAuthTokenStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AuthTokenRecord> _tokensByHash = new(StringComparer.Ordinal);

    public InMemoryAuthTokenStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<AuthTokenRecord> CreateAsync(
        Guid tokenId,
        string tokenHash,
        string userId,
        string purpose,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        if (tokenId == Guid.Empty)
        {
            throw new ArgumentException("Token ID must not be empty.", nameof(tokenId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        KernApiTokenManager.ValidateUserId(userId);
        KernAuthTokenManager.ValidatePurpose(purpose);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_tokensByHash.ContainsKey(tokenHash))
            {
                throw new InvalidOperationException("An auth token with the same hash already exists.");
            }

            if (_tokensByHash.Values.Any(existing => existing.TokenId == tokenId))
            {
                throw new InvalidOperationException($"An auth token with ID '{tokenId:D}' already exists.");
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            AuthTokenRecord stored = new(
                tokenId,
                userId,
                purpose,
                CreatedAt: now,
                ExpiresAt: expiresAt.ToUniversalTime(),
                ConsumedAt: null);

            _tokensByHash[tokenHash] = stored;
            return Task.FromResult(stored);
        }
    }

    public Task<AuthTokenRecord?> ConsumeByHashAsync(
        string tokenHash,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        KernAuthTokenManager.ValidatePurpose(purpose);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_tokensByHash.TryGetValue(tokenHash, out AuthTokenRecord? record))
            {
                return Task.FromResult<AuthTokenRecord?>(null);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (!string.Equals(record.Purpose, purpose, StringComparison.Ordinal)
                || record.ConsumedAt is not null
                || record.ExpiresAt <= now)
            {
                return Task.FromResult<AuthTokenRecord?>(null);
            }

            AuthTokenRecord consumed = record with { ConsumedAt = now };
            _tokensByHash[tokenHash] = consumed;
            return Task.FromResult<AuthTokenRecord?>(consumed);
        }
    }

    public Task<int> RevokeActiveForUserAsync(
        string userId,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        KernAuthTokenManager.ValidatePurpose(purpose);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<string> keysToRevoke = [];

            foreach (KeyValuePair<string, AuthTokenRecord> entry in _tokensByHash)
            {
                AuthTokenRecord record = entry.Value;
                if (string.Equals(record.UserId, userId, StringComparison.Ordinal)
                    && string.Equals(record.Purpose, purpose, StringComparison.Ordinal)
                    && record.ConsumedAt is null
                    && record.ExpiresAt > now)
                {
                    keysToRevoke.Add(entry.Key);
                }
            }

            foreach (string key in keysToRevoke)
            {
                _tokensByHash[key] = _tokensByHash[key] with { ConsumedAt = now };
            }

            return Task.FromResult(keysToRevoke.Count);
        }
    }

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<string> keysToRemove = [];

            foreach (KeyValuePair<string, AuthTokenRecord> entry in _tokensByHash)
            {
                if (entry.Value.ConsumedAt is not null || entry.Value.ExpiresAt <= now)
                {
                    keysToRemove.Add(entry.Key);
                }
            }

            foreach (string key in keysToRemove)
            {
                _tokensByHash.Remove(key);
            }

            return Task.FromResult(keysToRemove.Count);
        }
    }
}
