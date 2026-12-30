namespace Kern.Core.Idempotency;

/// <summary>
/// Backing storage contract for multi-node HTTP <c>Idempotency-Key</c> deduplication and replay.
/// Implementations accept only SHA-256 hashed scope and request identifiers so raw keys,
/// user IDs, and request payloads never enter backing storage keys (Rule 14).
/// </summary>
public interface IIdempotencyStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<IdempotencyClaimResult> TryClaimAsync(
        string scopeHash,
        string requestHash,
        Guid ownerToken,
        TimeSpan inFlightTimeout,
        CancellationToken cancellationToken = default);

    Task<bool> CompleteAsync(
        string scopeHash,
        Guid ownerToken,
        string requestHash,
        IdempotencyRecord response,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    Task<bool> ReleaseAsync(
        string scopeHash,
        Guid ownerToken,
        CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
}
