using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Kern.Storage.Drivers;

/// <summary>
/// Multi-node safe S3-compatible <see cref="IKernStorage"/> driver built on <c>AWSSDK.S3</c>.
/// Works with AWS S3, Cloudflare R2, MinIO, DigitalOcean Spaces, and any S3-compatible endpoint.
/// </summary>
public sealed class S3Storage : IKernStorage, IDisposable
{
    private const long _inMemoryStagingThresholdBytes = 1024L * 1024L;
    private readonly KernStorageOptions _options;
    private readonly KernS3StorageOptions _s3Options;
    private readonly IAmazonS3 _client;
    private readonly bool _ownsClient;
    private readonly TimeProvider _timeProvider;
    private bool _disposed;

    public S3Storage(KernStorageOptions options, TimeProvider? timeProvider = null)
        : this(options, CreateClient(options), ownsClient: true, timeProvider)
    {
    }

    public S3Storage(
        KernStorageOptions options,
        IAmazonS3 client,
        bool ownsClient = false,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(client);

        if (options.S3 is null)
        {
            throw new ArgumentException("S3 options must be configured for S3Storage.", nameof(options));
        }

        _options = options;
        _s3Options = options.S3;
        _client = client;
        _ownsClient = ownsClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string DriverName => "s3";

    public async Task<StorageObjectMetadata> PutAsync(
        string key,
        Stream content,
        StoragePutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(content);

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "put");
        Stream? stagedStream = null;
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);
            string contentType = KernStorageValidator.ValidateContentType(options?.ContentType, _options);
            IReadOnlyDictionary<string, string> customMetadata = KernStorageValidator.ValidateCustomMetadata(options?.CustomMetadata);

            StorageStreamHelpers.ValidateDeclaredLength(content, options?.ContentLength, _options.MaxUploadBytes);

            Stream uploadStream;
            long uploadLength;

            if (content.CanSeek)
            {
                uploadLength = content.Length - content.Position;
                uploadStream = content;
            }
            else
            {
                (stagedStream, uploadLength) = await StageNonSeekableStreamAsync(
                    content,
                    _options.MaxUploadBytes,
                    cancellationToken);
                uploadStream = stagedStream;
            }

            PutObjectRequest request = new()
            {
                BucketName = _s3Options.Bucket,
                Key = fullKey,
                InputStream = uploadStream,
                AutoCloseStream = false,
                ContentType = contentType,
                DisablePayloadSigning = _s3Options.DisablePayloadSigning,
            };

            request.Headers.ContentLength = uploadLength;

            foreach ((string metaKey, string metaValue) in customMetadata)
            {
                request.Metadata[metaKey] = metaValue;
            }

            PutObjectResponse response = await _client.PutObjectAsync(request, cancellationToken);

            StorageObjectMetadata metadata = new(
                Key: normalizedKey,
                Size: uploadLength,
                ContentType: contentType,
                ETag: response.ETag,
                LastModified: _timeProvider.GetUtcNow(),
                CustomMetadata: customMetadata);

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "put", "ok", uploadLength);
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
        finally
        {
            if (stagedStream is not null)
            {
                await stagedStream.DisposeAsync();
            }
        }
    }

    public async Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "get");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);

            GetObjectResponse response;
            try
            {
                response = await _client.GetObjectAsync(
                    new GetObjectRequest
                    {
                        BucketName = _s3Options.Bucket,
                        Key = fullKey,
                    },
                    cancellationToken);
            }
            catch (AmazonS3Exception ex) when (IsNotFound(ex))
            {
                KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "not_found");
                return null;
            }

            StorageObjectMetadata metadata = MapMetadata(
                normalizedKey,
                response.ContentLength > 0 ? response.ContentLength : response.Headers.ContentLength,
                response.Headers.ContentType,
                response.ETag,
                response.LastModified,
                response.Metadata);

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "get", "ok", metadata.Size);
            return new StorageObject(metadata, response.ResponseStream, owner: response);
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

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "delete");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);

            bool existed = await HeadExistsInternalAsync(fullKey, cancellationToken);
            if (!existed)
            {
                KernStorageValidator.CompleteStorageActivity(activity, DriverName, "delete", "not_found");
                return false;
            }

            _ = await _client.DeleteObjectAsync(
                new DeleteObjectRequest
                {
                    BucketName = _s3Options.Bucket,
                    Key = fullKey,
                },
                cancellationToken);

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "delete", "ok");
            return true;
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

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "exists");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);

            bool exists = await HeadExistsInternalAsync(fullKey, cancellationToken);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "exists", exists ? "ok" : "not_found");
            return exists;
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "exists", "rejected");
            throw;
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "exists", "error");
            throw;
        }
    }

    public async Task<StorageObjectMetadata?> GetMetadataAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "metadata");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);

            GetObjectMetadataResponse response;
            try
            {
                response = await _client.GetObjectMetadataAsync(
                    new GetObjectMetadataRequest
                    {
                        BucketName = _s3Options.Bucket,
                        Key = fullKey,
                    },
                    cancellationToken);
            }
            catch (AmazonS3Exception ex) when (IsNotFound(ex))
            {
                KernStorageValidator.CompleteStorageActivity(activity, DriverName, "metadata", "not_found");
                return null;
            }

            StorageObjectMetadata metadata = MapMetadata(
                normalizedKey,
                response.ContentLength > 0 ? response.ContentLength : response.Headers.ContentLength,
                response.Headers.ContentType,
                response.ETag,
                response.LastModified,
                response.Metadata);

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

    public async Task<StorageSignedUrl> CreateSignedDownloadUrlAsync(
        string key,
        StorageSignedUrlOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "sign_download");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);
            TimeSpan lifetime = KernStorageValidator.ValidateSignedUrlLifetime(options?.ExpiresIn, _options);
            string? downloadFileName = KernStorageValidator.ValidateDownloadFileName(options?.DownloadFileName);

            DateTimeOffset expiresAt = _timeProvider.GetUtcNow().Add(lifetime);
            GetPreSignedUrlRequest request = new()
            {
                BucketName = _s3Options.Bucket,
                Key = fullKey,
                Verb = HttpVerb.GET,
                Expires = expiresAt.UtcDateTime,
            };

            if (!string.IsNullOrEmpty(downloadFileName))
            {
                request.ResponseHeaderOverrides.ContentDisposition = $"attachment; filename=\"{downloadFileName}\"";
            }

            string url = await _client.GetPreSignedURLAsync(request);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_download", "ok");
            return new StorageSignedUrl(new Uri(url, UriKind.Absolute), expiresAt, "GET");
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_download", "rejected");
            throw;
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_download", "error");
            throw;
        }
    }

    public async Task<StorageSignedUrl> CreateSignedUploadUrlAsync(
        string key,
        StorageSignedUrlOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "sign_upload");
        try
        {
            string normalizedKey = KernStorageValidator.ValidateAndNormalizeKey(key);
            string fullKey = KernStorageValidator.ApplyKeyPrefix(normalizedKey, _options.KeyPrefix);
            TimeSpan lifetime = KernStorageValidator.ValidateSignedUrlLifetime(options?.ExpiresIn, _options);
            string? contentType = options?.ContentType is not null
                ? KernStorageValidator.ValidateContentType(options.ContentType, _options)
                : null;

            DateTimeOffset expiresAt = _timeProvider.GetUtcNow().Add(lifetime);
            GetPreSignedUrlRequest request = new()
            {
                BucketName = _s3Options.Bucket,
                Key = fullKey,
                Verb = HttpVerb.PUT,
                Expires = expiresAt.UtcDateTime,
            };

            if (!string.IsNullOrEmpty(contentType))
            {
                request.ContentType = contentType;
            }

            string url = await _client.GetPreSignedURLAsync(request);
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_upload", "ok");
            return new StorageSignedUrl(new Uri(url, UriKind.Absolute), expiresAt, "PUT");
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_upload", "rejected");
            throw;
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "sign_upload", "error");
            throw;
        }
    }

    public async Task CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using Activity? activity = KernStorageValidator.StartStorageActivity(DriverName, "health");
        try
        {
            _ = await _client.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = _s3Options.Bucket,
                    MaxKeys = 1,
                },
                cancellationToken);

            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "health", "ok");
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, DriverName, "health", "error");
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    private async Task<bool> HeadExistsInternalAsync(string fullKey, CancellationToken cancellationToken)
    {
        try
        {
            _ = await _client.GetObjectMetadataAsync(
                new GetObjectMetadataRequest
                {
                    BucketName = _s3Options.Bucket,
                    Key = fullKey,
                },
                cancellationToken);
            return true;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return false;
        }
    }

    private static async Task<(Stream Stream, long Length)> StageNonSeekableStreamAsync(
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (maxBytes <= _inMemoryStagingThresholdBytes)
        {
            MemoryStream memory = new();
            try
            {
                (long length, _) = await StorageStreamHelpers.CopyBoundedWithHashAsync(
                    source,
                    memory,
                    maxBytes,
                    cancellationToken);
                memory.Position = 0;
                return (memory, length);
            }
            catch
            {
                await memory.DisposeAsync();
                throw;
            }
        }

        string tempFile = Path.Combine(Path.GetTempPath(), $"kern-s3-{Guid.NewGuid():N}.tmp");
        FileStream file = new(
            tempFile,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);

        try
        {
            (long length, _) = await StorageStreamHelpers.CopyBoundedWithHashAsync(
                source,
                file,
                maxBytes,
                cancellationToken);
            file.Position = 0;
            return (file, length);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private static StorageObjectMetadata MapMetadata(
        string normalizedKey,
        long contentLength,
        string? contentType,
        string? etag,
        DateTime? lastModified,
        MetadataCollection? s3Metadata)
    {
        IReadOnlyDictionary<string, string> custom = StorageObjectMetadata.EmptyMetadata;
        if (s3Metadata is { Count: > 0 })
        {
            Dictionary<string, string> dict = new(StringComparer.OrdinalIgnoreCase);
            foreach (string rawKey in s3Metadata.Keys)
            {
                string cleanKey = rawKey.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase)
                    ? rawKey["x-amz-meta-".Length..]
                    : rawKey;
#pragma warning disable CA1308 // S3 user metadata header keys are canonically lowercase.
                dict[cleanKey.ToLowerInvariant()] = s3Metadata[rawKey];
#pragma warning restore CA1308
            }

            custom = new ReadOnlyDictionary<string, string>(dict);
        }

        DateTimeOffset modified = lastModified.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(lastModified.Value, DateTimeKind.Utc))
            : DateTimeOffset.UnixEpoch;

        return new StorageObjectMetadata(
            Key: normalizedKey,
            Size: contentLength,
            ContentType: string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
            ETag: etag,
            LastModified: modified,
            CustomMetadata: custom);
    }

    private static bool IsNotFound(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.NotFound ||
        string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.Ordinal) ||
        string.Equals(ex.ErrorCode, "NotFound", StringComparison.Ordinal);

    private static AmazonS3Client CreateClient(KernStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.S3 is null)
        {
            throw new ArgumentException("S3 options must be configured for S3Storage.", nameof(options));
        }

        KernS3StorageOptions s3 = options.S3;
        AmazonS3Config config = new()
        {
            ForcePathStyle = s3.ForcePathStyle,
        };

        if (s3.ServiceUrl is not null)
        {
            config.ServiceURL = s3.ServiceUrl.ToString();
            config.AuthenticationRegion = s3.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(s3.Region);
        }

        if (!string.IsNullOrWhiteSpace(s3.AccessKeyId) && !string.IsNullOrWhiteSpace(s3.SecretAccessKey))
        {
            BasicAWSCredentials credentials = new(s3.AccessKeyId, s3.SecretAccessKey);
            return new AmazonS3Client(credentials, config);
        }

        return new AmazonS3Client(config);
    }
}
