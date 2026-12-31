namespace Kern.Core.Audit;

/// <summary>
/// Backing storage driver for the multi-node Kern audit trail.
/// Implementations include <see cref="InMemoryAuditStore"/> (dev/tests) and <c>PostgresAuditStore</c>.
/// </summary>
public interface IAuditStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<AuditEvent> AppendAsync(AuditEventWrite record, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditEvent>> AppendBatchAsync(IReadOnlyList<AuditEventWrite> records, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default);

    Task<long> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default);

    Task<AuditStats> GetStatsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// High-level application service for recording, querying, and pruning Rule 14-redacted audit events.
/// </summary>
public interface IKernAuditLog
{
    Task<AuditEvent> RecordAsync(AuditEventInput input, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditEvent>> RecordBatchAsync(IReadOnlyList<AuditEventInput> inputs, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery? query = null, CancellationToken cancellationToken = default);

    Task<long> PruneAsync(TimeSpan? olderThan = null, CancellationToken cancellationToken = default);

    Task<AuditStats> GetStatsAsync(CancellationToken cancellationToken = default);
}
