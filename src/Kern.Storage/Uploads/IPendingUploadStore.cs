namespace Kern.Storage.Uploads;

/// <summary>
/// Multi-node safe store tracking direct presigned uploads between presign, confirmation,
/// and orphan cleanup.
/// </summary>
public interface IPendingUploadStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task CreateAsync(PendingUploadRecord record, CancellationToken cancellationToken = default);

    Task<PendingUploadRecord?> GetAsync(Guid uploadId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically transitions a non-expired <see cref="PendingUploadStatus.Pending"/> upload to
    /// <see cref="PendingUploadStatus.Confirmed"/> using the authoritative store clock.
    /// </summary>
    Task<bool> TryConfirmAsync(Guid uploadId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically transitions a <see cref="PendingUploadStatus.Pending"/> upload to
    /// <see cref="PendingUploadStatus.Rejected"/>.
    /// </summary>
    Task<bool> TryRejectAsync(Guid uploadId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims up to <paramref name="limit"/> expired <see cref="PendingUploadStatus.Pending"/>
    /// uploads by marking them <see cref="PendingUploadStatus.Expired"/> so concurrent cleanup nodes
    /// never process the same orphan twice.
    /// </summary>
    Task<IReadOnlyList<PendingUploadRecord>> ClaimExpiredAsync(int limit, CancellationToken cancellationToken = default);
}
