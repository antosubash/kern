namespace Kern.Storage;

/// <summary>
/// Unified, multi-node safe object and file storage abstraction backed by pluggable drivers
/// (S3-compatible object storage in production, local disk for zero-config dev, and in-memory for tests).
/// </summary>
public interface IKernStorage
{
    /// <summary>
    /// Short identifier for the active driver (for example <c>s3</c>, <c>local</c>, or <c>in-memory</c>).
    /// </summary>
    string DriverName { get; }

    /// <summary>
    /// Streams an object into storage under <paramref name="key"/>, enforcing path safety,
    /// configured maximum upload size, and allowlisted content types.
    /// </summary>
    Task<StorageObjectMetadata> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a stored object for streaming download, or returns <see langword="null"/> when the key does not exist.
    /// Callers must dispose the returned <see cref="StorageObject"/>.
    /// </summary>
    Task<StorageObject?> GetAsync(
        string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the object at <paramref name="key"/>. Returns <see langword="true"/> if an object was deleted,
    /// or <see langword="false"/> if the key did not exist.
    /// </summary>
    Task<bool> DeleteAsync(
        string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether an object exists at <paramref name="key"/>.
    /// </summary>
    Task<bool> ExistsAsync(
        string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves metadata for the object at <paramref name="key"/>, or returns <see langword="null"/> if it does not exist.
    /// </summary>
    Task<StorageObjectMetadata?> GetMetadataAsync(
        string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates a time-limited signed URL for downloading the object at <paramref name="key"/>.
    /// </summary>
    Task<StorageSignedUrl> CreateSignedDownloadUrlAsync(
        string key,
        StorageSignedUrlOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates a time-limited signed URL for uploading an object to <paramref name="key"/>.
    /// </summary>
    Task<StorageSignedUrl> CreateSignedUploadUrlAsync(
        string key,
        StorageSignedUrlOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that the configured storage backend is reachable and operational without exposing credentials.
    /// </summary>
    Task CheckHealthAsync(CancellationToken cancellationToken = default);
}
