namespace Kern.Auth.Stores;

public sealed class InMemoryApiTokenStore : IApiTokenStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ApiTokenSummary> _tokensByHash = new(StringComparer.Ordinal);

    public InMemoryApiTokenStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<ApiTokenSummary> CreateAsync(
        Guid tokenId,
        string tokenHash,
        string userId,
        string name,
        IReadOnlyList<string> scopes,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default)
    {
        if (tokenId == Guid.Empty)
        {
            throw new ArgumentException("Token ID must not be empty.", nameof(tokenId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        KernApiTokenManager.ValidateUserId(userId);
        string normalizedName = KernApiTokenManager.ValidateAndNormalizeName(name);
        ArgumentNullException.ThrowIfNull(scopes);
        IReadOnlyList<string> normalizedScopes = KernApiTokenManager.ValidateAndNormalizeScopes(scopes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_tokensByHash.ContainsKey(tokenHash))
            {
                throw new InvalidOperationException("An API token with the same hash already exists.");
            }

            if (_tokensByHash.Values.Any(existing => existing.TokenId == tokenId))
            {
                throw new InvalidOperationException($"An API token with ID '{tokenId:D}' already exists.");
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            ApiTokenSummary stored = new(
                tokenId,
                userId,
                normalizedName,
                [.. normalizedScopes],
                CreatedAt: now,
                LastUsedAt: null,
                ExpiresAt: expiresAt?.ToUniversalTime(),
                RevokedAt: null);

            _tokensByHash[tokenHash] = stored;
            return Task.FromResult(Clone(stored));
        }
    }

    public Task<ApiTokenSummary?> ValidateAndTouchByHashAsync(
        string tokenHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_tokensByHash.TryGetValue(tokenHash, out ApiTokenSummary? record))
            {
                return Task.FromResult<ApiTokenSummary?>(null);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (record.RevokedAt is not null || (record.ExpiresAt is not null && record.ExpiresAt <= now))
            {
                return Task.FromResult<ApiTokenSummary?>(null);
            }

            ApiTokenSummary touched = record with { LastUsedAt = now };
            _tokensByHash[tokenHash] = touched;
            return Task.FromResult<ApiTokenSummary?>(Clone(touched));
        }
    }

    public Task<bool> RevokeByIdAsync(
        Guid tokenId,
        CancellationToken cancellationToken = default)
    {
        if (tokenId == Guid.Empty)
        {
            throw new ArgumentException("Token ID must not be empty.", nameof(tokenId));
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            foreach (KeyValuePair<string, ApiTokenSummary> entry in _tokensByHash)
            {
                if (entry.Value.TokenId != tokenId)
                {
                    continue;
                }

                if (entry.Value.RevokedAt is not null)
                {
                    return Task.FromResult(false);
                }

                DateTimeOffset now = _timeProvider.GetUtcNow();
                _tokensByHash[entry.Key] = entry.Value with { RevokedAt = now };
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }

    public Task<int> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<string> keysToRevoke = [];

            foreach (KeyValuePair<string, ApiTokenSummary> entry in _tokensByHash)
            {
                ApiTokenSummary record = entry.Value;
                if (string.Equals(record.UserId, userId, StringComparison.Ordinal)
                    && record.RevokedAt is null
                    && (record.ExpiresAt is null || record.ExpiresAt > now))
                {
                    keysToRevoke.Add(entry.Key);
                }
            }

            foreach (string key in keysToRevoke)
            {
                _tokensByHash[key] = _tokensByHash[key] with { RevokedAt = now };
            }

            return Task.FromResult(keysToRevoke.Count);
        }
    }

    public Task<IReadOnlyList<ApiTokenSummary>> ListActiveAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (userId is not null)
        {
            KernApiTokenManager.ValidateUserId(userId);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            IEnumerable<ApiTokenSummary> query = _tokensByHash.Values
                .Where(record => record.RevokedAt is null && (record.ExpiresAt is null || record.ExpiresAt > now));

            if (userId is not null)
            {
                query = query.Where(record => string.Equals(record.UserId, userId, StringComparison.Ordinal));
            }

            List<ApiTokenSummary> results =
            [
                .. query
                    .OrderByDescending(static record => record.CreatedAt)
                    .ThenBy(static record => record.TokenId)
                    .Take(limit)
                    .Select(Clone)
            ];

            return Task.FromResult<IReadOnlyList<ApiTokenSummary>>(results);
        }
    }

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<string> keysToRemove = [];

            foreach (KeyValuePair<string, ApiTokenSummary> entry in _tokensByHash)
            {
                if (entry.Value.RevokedAt is not null
                    || (entry.Value.ExpiresAt is not null && entry.Value.ExpiresAt <= now))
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

    private static ApiTokenSummary Clone(ApiTokenSummary record) =>
        record with { Scopes = [.. record.Scopes] };
}
