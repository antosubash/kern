using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kern.Storage.Drivers;

/// <summary>
/// Local filesystem <see cref="IKernStorage"/> driver strictly for zero-config local development,
/// with canonical path-traversal guards and atomic writes. Do not use in multi-node production.
/// </summary>
public sealed class LocalFileStorage : IKernStorage
{
    private readonly KernStorageOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly byte[] _signingKey;
    private readonly string _rootFullPath;
    private readonly string _objectsRoot;
    private readonly string _objectsRootWithSep;
    private readonly string _metaRoot;
    private readonly string _tmpRoot;

    public LocalFileStorage(KernStorageOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.LocalRootPath))
        {
            throw new ArgumentException("LocalRootPath must be configured for LocalFileStorage.", nameof(options));
        }

        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _signingKey = KernStorageValidator.ResolveSigningKey(options);

        _rootFullPath = Path.GetFullPath(options.LocalRootPath);
        _objectsRoot = Path.Combine(_rootFullPath, "objects");
        _objectsRootWithSep = _objectsRoot[^1] == Path.DirectorySeparatorChar
            ? _objectsRoot
            : _objectsRoot + Path.DirectorySeparatorChar;
        _metaRoot = Path.Combine(_rootFullPath, "meta");
        _tmpRoot = Path.Combine(_rootFullPath, "tmp");
    }

    public string DriverName => "local";

    internal byte[] SigningKey => _signingKey;

    public async Task<StorageObjectMetadata> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "put");
        string? tempPath = null;
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);
            string contentType = KernStorageValidator.ValidateContentType(options?.ContentType, _options);
            IReadOnlyDictionary<string, string> customMetadata = KernStorageValidator.ValidateCustomMetadata(options?.CustomMetadata);

            StorageStreamHelpers.ValidateDeclaredLength(content, options?.ContentLength, _options.MaxUploadBytes);

            EnsureDirectories();
            string objectPath = ResolveSafeObjectPath(fullKey);
            string? parentDir = Path.GetDirectoryName(objectPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
                EnsureNoSymlinkEscape(parentDir);
            }

            tempPath = Path.Combine(_tmpRoot, $"{Guid.NewGuid():N}.tmp");
            long bytesWritten;
            string etag;

            await using (FileStream tempStream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                (bytesWritten, etag) = await StorageStreamHelpers.CopyBoundedWithHashAsync(
                    content,
                    tempStream,
                    _options.MaxUploadBytes,
                    cancellationToken);
                await tempStream.FlushAsync(cancellationToken);
            }

            File.Move(tempPath, objectPath, overwrite: true);
            tempPath = null;

            DateTimeOffset now = _timeProvider.GetUtcNow();
            StorageObjectMetadata metadata = new(
                Key: normalizedKey,
                Size: bytesWritten,
                ContentType: contentType,
                ETag: etag,
                LastModified: now,
                CustomMetadata: customMetadata);

            await WriteMetadataAsync(fullKey, metadata, cancellationToken);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "put", "ok", bytesWritten);
            return metadata;
        }
        catch (StorageValidationException)
        {
            TryDeleteFile(tempPath);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "put", "rejected");
            throw;
        }
        catch (Exception)
        {
            TryDeleteFile(tempPath);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "put", "error");
            throw;
        }
    }

    public async Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "get");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);
            string objectPath = ResolveSafeObjectPath(fullKey);

            if (!File.Exists(objectPath))
            {
                KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "not_found");
                return null;
            }

            EnsureNoSymlinkEscape(objectPath);
            StorageObjectMetadata metadata = await ReadOrBuildMetadataAsync(fullKey, normalizedKey, objectPath, cancellationToken);

            FileStream stream = new(
                objectPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "ok", metadata.Size);
            return new StorageObject(metadata, stream);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "rejected");
            throw;
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "error");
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
            string objectPath = ResolveSafeObjectPath(fullKey);
            string metaPath = ResolveMetadataPath(fullKey);

            bool existed = File.Exists(objectPath);
            if (existed)
            {
                EnsureNoSymlinkEscape(objectPath);
                File.Delete(objectPath);
            }

            TryDeleteFile(metaPath);

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "delete", existed ? "ok" : "not_found");
            return Task.FromResult(existed);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "delete", "rejected");
            throw;
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "delete", "error");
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
            string objectPath = ResolveSafeObjectPath(fullKey);

            bool exists = File.Exists(objectPath);
            if (exists)
            {
                EnsureNoSymlinkEscape(objectPath);
            }

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "exists", exists ? "ok" : "not_found");
            return Task.FromResult(exists);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "exists", "rejected");
            throw;
        }
    }

    public async Task<StorageObjectMetadata?> GetMetadataAsync(string key, CancellationToken cancellationToken = default)
    {
        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "metadata");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);
            string objectPath = ResolveSafeObjectPath(fullKey);

            if (!File.Exists(objectPath))
            {
                KernStorageValidator.CompleteStorageActivity(activity, DriverName, "metadata", "not_found");
                return null;
            }

            EnsureNoSymlinkEscape(objectPath);
            StorageObjectMetadata metadata = await ReadOrBuildMetadataAsync(fullKey, normalizedKey, objectPath, cancellationToken);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "metadata", "ok");
            return metadata;
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "metadata", "rejected");
            throw;
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "metadata", "error");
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

    public async Task CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "health");
        string? probePath = null;
        try
        {
            EnsureDirectories();
            probePath = Path.Combine(_tmpRoot, $".health-{Guid.NewGuid():N}");
            await File.WriteAllBytesAsync(probePath, [0x6B], cancellationToken);
            File.Delete(probePath);
            probePath = null;

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "health", "ok");
        }
        catch (Exception)
        {
            TryDeleteFile(probePath);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "health", "error");
            throw;
        }
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(_objectsRoot);
        Directory.CreateDirectory(_metaRoot);
        Directory.CreateDirectory(_tmpRoot);
    }

    private string ResolveSafeObjectPath(string fullKey)
    {
        string relativeOsPath = fullKey.Replace('/', Path.DirectorySeparatorChar);
        string candidate = Path.GetFullPath(Path.Combine(_objectsRoot, relativeOsPath));

        if (!candidate.StartsWith(_objectsRootWithSep, StringComparison.Ordinal))
        {
            throw new StorageValidationException("Resolved storage path escapes the configured root directory.");
        }

        return candidate;
    }

    private void EnsureNoSymlinkEscape(string targetPath)
    {
        string? current = targetPath;
        while (!string.IsNullOrEmpty(current) &&
               current.StartsWith(_objectsRootWithSep, StringComparison.Ordinal))
        {
            FileSystemInfo? info = File.Exists(current)
                ? new FileInfo(current)
                : Directory.Exists(current)
                    ? new DirectoryInfo(current)
                    : null;

            if (info?.LinkTarget is not null)
            {
                throw new StorageValidationException("Symbolic links are not permitted inside local storage.");
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private string ResolveMetadataPath(string fullKey)
    {
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fullKey)));
        return Path.Combine(_metaRoot, $"{hash}.json");
    }

    private async Task WriteMetadataAsync(
        string fullKey,
        StorageObjectMetadata metadata,
        CancellationToken cancellationToken)
    {
        string metaPath = ResolveMetadataPath(fullKey);
        string tempMetaPath = Path.Combine(_tmpRoot, $"{Guid.NewGuid():N}.meta.tmp");
        try
        {
            StoredMetadataDto dto = new(
                metadata.Key,
                metadata.Size,
                metadata.ContentType,
                metadata.ETag,
                metadata.LastModified,
                new Dictionary<string, string>(metadata.CustomMetadata, StringComparer.OrdinalIgnoreCase));

            await using (FileStream stream = new(
                tempMetaPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, dto, cancellationToken: cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(tempMetaPath, metaPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempMetaPath);
            throw;
        }
    }

    private async Task<StorageObjectMetadata> ReadOrBuildMetadataAsync(
        string fullKey,
        string normalizedKey,
        string objectPath,
        CancellationToken cancellationToken)
    {
        string metaPath = ResolveMetadataPath(fullKey);
        if (File.Exists(metaPath))
        {
            await using FileStream stream = new(
                metaPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous);

            StoredMetadataDto? dto = await JsonSerializer.DeserializeAsync<StoredMetadataDto>(
                stream,
                cancellationToken: cancellationToken);

            if (dto is not null)
            {
                IReadOnlyDictionary<string, string> custom = dto.CustomMetadata is { Count: > 0 }
                    ? new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(dto.CustomMetadata, StringComparer.OrdinalIgnoreCase))
                    : StorageObjectMetadata.EmptyMetadata;

                return new StorageObjectMetadata(
                    Key: normalizedKey,
                    Size: dto.Size,
                    ContentType: dto.ContentType,
                    ETag: dto.ETag,
                    LastModified: dto.LastModified,
                    CustomMetadata: custom);
            }
        }

        FileInfo fileInfo = new(objectPath);
        return new StorageObjectMetadata(
            Key: normalizedKey,
            Size: fileInfo.Length,
            ContentType: "application/octet-stream",
            ETag: null,
            LastModified: new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero),
            CustomMetadata: StorageObjectMetadata.EmptyMetadata);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temporary files.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temporary files.
        }
    }

    private sealed record StoredMetadataDto(
        string Key,
        long Size,
        string ContentType,
        string? ETag,
        DateTimeOffset LastModified,
        Dictionary<string, string>? CustomMetadata);
}
