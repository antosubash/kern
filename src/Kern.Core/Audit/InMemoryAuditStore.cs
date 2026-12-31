namespace Kern.Core.Audit;

/// <summary>
/// Thread-safe, instance-scoped in-memory <see cref="IAuditStore"/> for unit tests
/// and zero-config local development (Rules 9 &amp; 19).
/// </summary>
public sealed class InMemoryAuditStore : IAuditStore
{
    private readonly Lock _gate = new();
    private readonly List<AuditEvent> _events = [];
    private readonly TimeProvider _timeProvider;
    private long _nextId;

    public InMemoryAuditStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string DriverName => "in-memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<AuditEvent> AppendAsync(AuditEventWrite record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        Dictionary<string, string> metadataCopy = new(record.Metadata, StringComparer.Ordinal);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        AuditEvent created;
        lock (_gate)
        {
            long id = ++_nextId;
            created = new AuditEvent(
                id,
                now,
                record.Action,
                record.ActorType,
                record.ActorIdHash,
                record.ResourceType,
                record.ResourceIdHash,
                record.ResourceKey,
                record.Outcome,
                record.TraceId,
                metadataCopy);
            _events.Add(created);
        }

        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<AuditEvent>> AppendBatchAsync(
        IReadOnlyList<AuditEventWrite> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();

        if (records.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<AuditEvent>>([]);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<AuditEvent> created = new(records.Count);

        lock (_gate)
        {
            foreach (AuditEventWrite record in records)
            {
                ArgumentNullException.ThrowIfNull(record);
                long id = ++_nextId;
                AuditEvent evt = new(
                    id,
                    now,
                    record.Action,
                    record.ActorType,
                    record.ActorIdHash,
                    record.ResourceType,
                    record.ResourceIdHash,
                    record.ResourceKey,
                    record.Outcome,
                    record.TraceId,
                    new Dictionary<string, string>(record.Metadata, StringComparer.Ordinal));
                _events.Add(evt);
                created.Add(evt);
            }
        }

        return Task.FromResult<IReadOnlyList<AuditEvent>>(created);
    }

    public Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        AuditQuery validated = KernAuditRedactor.ValidateQuery(query);
        List<AuditEvent> results = [];

        lock (_gate)
        {
            for (int i = _events.Count - 1; i >= 0 && results.Count < validated.Limit; i--)
            {
                AuditEvent candidate = _events[i];
                if (!Matches(candidate, validated))
                {
                    continue;
                }

                results.Add(candidate);
            }
        }

        return Task.FromResult<IReadOnlyList<AuditEvent>>(results);
    }

    public Task<long> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        long removed;
        lock (_gate)
        {
            removed = _events.RemoveAll(entry => entry.OccurredAt < olderThan);
        }

        return Task.FromResult(removed);
    }

    public Task<AuditStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset cutoff = _timeProvider.GetUtcNow().AddHours(-24);
        long total;
        long last24h = 0;
        long denied24h = 0;
        long failure24h = 0;

        lock (_gate)
        {
            total = _events.Count;
            foreach (AuditEvent entry in _events)
            {
                if (entry.OccurredAt < cutoff)
                {
                    continue;
                }

                last24h++;
                if (entry.Outcome == AuditOutcome.Denied)
                {
                    denied24h++;
                }
                else if (entry.Outcome == AuditOutcome.Failure)
                {
                    failure24h++;
                }
            }
        }

        return Task.FromResult(new AuditStats(DriverName, total, last24h, denied24h, failure24h));
    }

    private static bool Matches(AuditEvent entry, AuditQuery query)
    {
        if (query.Action is not null && !string.Equals(entry.Action, query.Action, StringComparison.Ordinal))
        {
            return false;
        }

        if (query.ActorType.HasValue && entry.ActorType != query.ActorType.Value)
        {
            return false;
        }

        if (query.ActorIdHash is not null && !string.Equals(entry.ActorIdHash, query.ActorIdHash, StringComparison.Ordinal))
        {
            return false;
        }

        if (query.ResourceType is not null && !string.Equals(entry.ResourceType, query.ResourceType, StringComparison.Ordinal))
        {
            return false;
        }

        if (query.Outcome.HasValue && entry.Outcome != query.Outcome.Value)
        {
            return false;
        }

        if (query.From.HasValue && entry.OccurredAt < query.From.Value)
        {
            return false;
        }

        if (query.To.HasValue && entry.OccurredAt > query.To.Value)
        {
            return false;
        }

        return true;
    }
}
