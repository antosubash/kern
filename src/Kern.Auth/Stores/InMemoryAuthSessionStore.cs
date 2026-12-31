namespace Kern.Auth.Stores;

public sealed class InMemoryAuthSessionStore : IAuthSessionStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AuthSessionRecord> _sessions = new(StringComparer.Ordinal);

    public InMemoryAuthSessionStore(TimeProvider timeProvider)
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
        Guid sessionId,
        string sessionKeyHash,
        string userId,
        byte[] ticketBytes,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must not be empty.", nameof(sessionId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(ticketBytes);
        if (ticketBytes.Length == 0)
        {
            throw new ArgumentException("Ticket bytes must not be empty.", nameof(ticketBytes));
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_sessions.ContainsKey(sessionKeyHash))
            {
                throw new InvalidOperationException("A session with the same key hash already exists.");
            }

            if (_sessions.Values.Any(existing => existing.SessionId == sessionId))
            {
                throw new InvalidOperationException($"A session with ID '{sessionId:D}' already exists.");
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            _sessions[sessionKeyHash] = new AuthSessionRecord(
                sessionId,
                userId,
                [.. ticketBytes],
                CreatedAt: now,
                LastSeenAt: now,
                ExpiresAt: expiresAt,
                RevokedAt: null);
        }

        return Task.CompletedTask;
    }

    public Task<AuthSessionRecord?> GetActiveByKeyHashAsync(
        string sessionKeyHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out AuthSessionRecord? record))
            {
                return Task.FromResult<AuthSessionRecord?>(null);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (record.RevokedAt is not null || record.ExpiresAt <= now)
            {
                return Task.FromResult<AuthSessionRecord?>(null);
            }

            AuthSessionRecord copy = record with { TicketBytes = [.. record.TicketBytes] };
            return Task.FromResult<AuthSessionRecord?>(copy);
        }
    }

    public Task<bool> RenewByKeyHashAsync(
        string sessionKeyHash,
        byte[] ticketBytes,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        ArgumentNullException.ThrowIfNull(ticketBytes);
        if (ticketBytes.Length == 0)
        {
            throw new ArgumentException("Ticket bytes must not be empty.", nameof(ticketBytes));
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out AuthSessionRecord? record))
            {
                return Task.FromResult(false);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (record.RevokedAt is not null || record.ExpiresAt <= now)
            {
                return Task.FromResult(false);
            }

            _sessions[sessionKeyHash] = record with
            {
                TicketBytes = [.. ticketBytes],
                ExpiresAt = expiresAt,
                LastSeenAt = now,
            };

            return Task.FromResult(true);
        }
    }

    public Task<Guid?> RevokeByKeyHashAsync(
        string sessionKeyHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out AuthSessionRecord? record) || record.RevokedAt is not null)
            {
                return Task.FromResult<Guid?>(null);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            _sessions[sessionKeyHash] = record with { RevokedAt = now };
            return Task.FromResult<Guid?>(record.SessionId);
        }
    }

    public Task<bool> RevokeByIdAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must not be empty.", nameof(sessionId));
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            foreach (KeyValuePair<string, AuthSessionRecord> entry in _sessions)
            {
                if (entry.Value.SessionId != sessionId)
                {
                    continue;
                }

                if (entry.Value.RevokedAt is not null)
                {
                    return Task.FromResult(false);
                }

                DateTimeOffset now = _timeProvider.GetUtcNow();
                _sessions[entry.Key] = entry.Value with { RevokedAt = now };
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }

    public Task<IReadOnlyList<Guid>> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<string> keysToRevoke = [];
            List<Guid> revokedIds = [];

            foreach (KeyValuePair<string, AuthSessionRecord> entry in _sessions)
            {
                AuthSessionRecord record = entry.Value;
                if (string.Equals(record.UserId, userId, StringComparison.Ordinal)
                    && record.RevokedAt is null
                    && record.ExpiresAt > now)
                {
                    keysToRevoke.Add(entry.Key);
                    revokedIds.Add(record.SessionId);
                }
            }

            foreach (string key in keysToRevoke)
            {
                _sessions[key] = _sessions[key] with { RevokedAt = now };
            }

            return Task.FromResult<IReadOnlyList<Guid>>(revokedIds);
        }
    }

    public Task<IReadOnlyList<Guid>> RevokeOtherForUserAsync(
        string userId,
        Guid exceptSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        cancellationToken.ThrowIfCancellationRequested();

        if (exceptSessionId == Guid.Empty)
        {
            return RevokeAllForUserAsync(userId, cancellationToken);
        }

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<string> keysToRevoke = [];
            List<Guid> revokedIds = [];

            foreach (KeyValuePair<string, AuthSessionRecord> entry in _sessions)
            {
                AuthSessionRecord record = entry.Value;
                if (string.Equals(record.UserId, userId, StringComparison.Ordinal)
                    && record.SessionId != exceptSessionId
                    && record.RevokedAt is null
                    && record.ExpiresAt > now)
                {
                    keysToRevoke.Add(entry.Key);
                    revokedIds.Add(record.SessionId);
                }
            }

            foreach (string key in keysToRevoke)
            {
                _sessions[key] = _sessions[key] with { RevokedAt = now };
            }

            return Task.FromResult<IReadOnlyList<Guid>>(revokedIds);
        }
    }

    public Task<IReadOnlyList<AuthSessionSummary>> ListActiveAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (userId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            IEnumerable<AuthSessionRecord> query = _sessions.Values
                .Where(record => record.RevokedAt is null && record.ExpiresAt > now);

            if (userId is not null)
            {
                query = query.Where(record => string.Equals(record.UserId, userId, StringComparison.Ordinal));
            }

            List<AuthSessionSummary> results =
            [
                .. query
                    .OrderByDescending(static record => record.LastSeenAt)
                    .ThenBy(static record => record.SessionId)
                    .Take(limit)
                    .Select(static record => new AuthSessionSummary(
                        record.SessionId,
                        record.UserId,
                        record.CreatedAt,
                        record.LastSeenAt,
                        record.ExpiresAt,
                        record.RevokedAt))
            ];

            return Task.FromResult<IReadOnlyList<AuthSessionSummary>>(results);
        }
    }

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<string> keysToRemove = [];

            foreach (KeyValuePair<string, AuthSessionRecord> entry in _sessions)
            {
                if (entry.Value.RevokedAt is not null || entry.Value.ExpiresAt <= now)
                {
                    keysToRemove.Add(entry.Key);
                }
            }

            foreach (string key in keysToRemove)
            {
                _sessions.Remove(key);
            }

            return Task.FromResult(keysToRemove.Count);
        }
    }
}
