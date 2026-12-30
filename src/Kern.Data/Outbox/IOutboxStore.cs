using System.Data.Common;

namespace Kern.Data.Outbox;

/// <summary>
/// Backing store contract for the multi-node transactional outbox.
/// Implementations must enforce fenced leases, deduplication, and transactional insert semantics.
/// </summary>
public interface IOutboxStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken);

    Task<OutboxEnqueueResult> InsertAsync(
        OutboxEnqueueRequest request,
        DbTransaction? transaction,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<OutboxClaimedMessage>> ClaimBatchAsync(
        int batchSize,
        TimeSpan leaseDuration,
        string workerId,
        CancellationToken cancellationToken);

    Task<bool> AckAsync(long id, Guid leaseToken, CancellationToken cancellationToken);

    Task<bool> FailAsync(
        long id,
        Guid leaseToken,
        string errorType,
        string? errorMessage,
        TimeSpan retryDelay,
        bool deadLetter,
        CancellationToken cancellationToken);

    Task<OutboxStats> GetStatsAsync(CancellationToken cancellationToken);

    Task<int> PruneDispatchedAsync(TimeSpan maxAge, CancellationToken cancellationToken);
}
