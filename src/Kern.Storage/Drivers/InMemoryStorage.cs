using System.Collections.Concurrent;
using System.Diagnostics;

namespace Kern.Storage.Drivers;

/// <summary>
/// Thread-safe, in-memory <see cref="IKernStorage"/> fake for deterministic unit and integration tests.
/// </summary>
public sealed class InMemoryStorage : IKernStorage
{
    private readonly KernStorageOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly byte[] _signingKey;
    private readonly ConcurrentDictionary<string, StoredEntry> _entries = new(StringComparer.Ordinal);

    public InMemoryStorage(KernStorageOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _signingKey = KernStorageValidator.ResolveSigningKey(options);
    }

    public string DriverName => "in-memory";

    internal byte[] SigningKey => _signingKey;

    public async Task<StorageObjectMetadata> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "put");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);
            string contentType = KernStorageValidator.ValidateContentType(options?.ContentType, _options);
            IReadOnlyDictionary<string, string> customMetadata = KernStorageValidator.ValidateCustomMetadata(options?.CustomMetadata);

            StorageStreamHelpers.ValidateDeclaredLength(content, options?.ContentLength, _options.MaxUploadBytes);
            (byte[] bytes, string etag) = await StorageStreamHelpers.ReadAllBoundedWithHashAsync(
                content,
                _options.MaxUploadBytes,
                cancellationToken);

            StorageObjectMetadata metadata = new(
                Key: normalizedKey,
                Size: bytes.LongLength,
                ContentType: contentType,
                ETag: etag,
                LastModified: _timeProvider.GetUtcNow(),
                CustomMetadata: customMetadata);

            _entries[fullKey] = new StoredEntry(bytes, metadata);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "put", "ok", bytes.LongLength);
            return metadata;
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "put", "rejected");
            throw;
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "put", "error");
            throw;
        }
    }

    public Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "get");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);

            if (!_entries.TryGetValue(fullKey, out StoredEntry? entry))
            {
                KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "not_found");
                return Task.FromResult<StorageObject?>(null);
            }

            MemoryStream stream = new(entry.Bytes, writable: false);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "ok", entry.Bytes.LongLength);
            return Task.FromResult<StorageObject?>(new StorageObject(entry.Metadata, stream));
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "rejected");
            throw;
        }
    }

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "delete");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);

            bool removed = _entries.TryRemove(fullKey, out _);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "delete", removed ? "ok" : "not_found");
            return Task.FromResult(removed);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "delete", "rejected");
            throw;
        }
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "exists");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);

            bool exists = _entries.ContainsKey(fullKey);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "exists", exists ? "ok" : "not_found");
            return Task.FromResult(exists);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "exists", "rejected");
            throw;
        }
    }

    public Task<StorageObjectMetadata?> GetMetadataAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "metadata");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);

            if (!_entries.TryGetValue(fullKey, out StoredEntry? entry))
            {
                KernStorageValidator.CompleteStorageActivity(activity, DriverName, "metadata", "not_found");
                return Task.FromResult<StorageObjectMetadata?>(null);
            }

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "metadata", "ok");
            return Task.FromResult<StorageObjectMetadata?>(entry.Metadata);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "metadata", "rejected");
            throw;
        }
    }

    public Task<StorageSignedUrl> CreateSignedDownloadUrlAsync(
        string key,
        StorageSignedUrlOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "sign_download");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            TimeSpan lifetime = KernStorageValidator.ValidateSignedUrlLifetime(options?.ExpiresIn, _options);
            string? downloadFileName = KernStorageValidator.ValidateDownloadFileName(options?.DownloadFileName);

            StorageSignedUrl signedUrl = KernStorageValidator.BuildLocalSignedUrl(
                normalizedKey,
                method: "GET",
                lifetime,
                contentType: null,
                downloadFileName,
                _options.LocalSignedUrlBaseUri,
                _signingKey,
                _timeProvider);

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_download", "ok");
            return Task.FromResult(signedUrl);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_download", "rejected");
            throw;
        }
    }

    public Task<StorageSignedUrl> CreateSignedUploadUrlAsync(
        string key,
        StorageSignedUrlOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "sign_upload");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            TimeSpan lifetime = KernStorageValidator.ValidateSignedUrlLifetime(options?.ExpiresIn, _options);
            string? contentType = options?.ContentType is not null
                ? KernStorageValidator.ValidateContentType(options.ContentType, _options)
                : null;

            StorageSignedUrl signedUrl = KernStorageValidator.BuildLocalSignedUrl(
                normalizedKey,
                method: "PUT",
                lifetime,
                contentType,
                downloadFileName: null,
                _options.LocalSignedUrlBaseUri,
                _signingKey,
                _timeProvider);

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_upload", "ok");
            return Task.FromResult(signedUrl);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_upload", "rejected");
            throw;
        }
    }

    public Task CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "health");
        KernStorageValidator.CompleteStorageActivity(activity, DriverName, "health", "ok");
        return Task.CompletedTask;
    }

    private sealed record StoredEntry(byte[] Bytes, StorageObjectMetadata Metadata);
}
