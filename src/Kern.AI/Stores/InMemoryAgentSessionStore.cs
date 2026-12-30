namespace Kern.AI.Stores;

public sealed class InMemoryAgentSessionStore : IAgentSessionStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AgentSessionRecord> _sessions = new(StringComparer.Ordinal);

    public InMemoryAgentSessionStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<AgentSessionRecord?> GetAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_sessions.GetValueOrDefault(sessionId));
        }
    }

    public Task<AgentSessionSaveResult> SaveAsync(
        string sessionId,
        string agentName,
        string stateJson,
        int expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateJson);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (expectedVersion == 0)
            {
                if (_sessions.TryGetValue(sessionId, out AgentSessionRecord? existing))
                {
                    return Task.FromResult(new AgentSessionSaveResult(Saved: false, existing.Version, Conflict: true));
                }

                _sessions[sessionId] = new AgentSessionRecord(
                    sessionId,
                    agentName,
                    stateJson,
                    Version: 1,
                    CreatedAt: now,
                    UpdatedAt: now);

                return Task.FromResult(new AgentSessionSaveResult(Saved: true, Version: 1, Conflict: false));
            }

            if (!_sessions.TryGetValue(sessionId, out AgentSessionRecord? current))
            {
                return Task.FromResult(new AgentSessionSaveResult(Saved: false, Version: 0, Conflict: true));
            }

            if (current.Version != expectedVersion)
            {
                return Task.FromResult(new AgentSessionSaveResult(Saved: false, current.Version, Conflict: true));
            }

            int nextVersion = expectedVersion + 1;
            _sessions[sessionId] = current with
            {
                AgentName = agentName,
                StateJson = stateJson,
                Version = nextVersion,
                UpdatedAt = now,
            };

            return Task.FromResult(new AgentSessionSaveResult(Saved: true, nextVersion, Conflict: false));
        }
    }

    public Task<IReadOnlyList<AgentSessionSummary>> ListAsync(
        string? agentName = null,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (agentName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            IEnumerable<AgentSessionRecord> query = _sessions.Values;
            if (agentName is not null)
            {
                query = query.Where(record => string.Equals(record.AgentName, agentName, StringComparison.Ordinal));
            }

            List<AgentSessionSummary> results =
            [
                .. query
                    .OrderByDescending(static record => record.UpdatedAt)
                    .ThenBy(static record => record.SessionId, StringComparer.Ordinal)
                    .Take(limit)
                    .Select(static record => new AgentSessionSummary(
                        record.SessionId,
                        record.AgentName,
                        record.Version,
                        record.CreatedAt,
                        record.UpdatedAt))
            ];

            return Task.FromResult<IReadOnlyList<AgentSessionSummary>>(results);
        }
    }

    public Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_sessions.Remove(sessionId));
        }
    }
}
