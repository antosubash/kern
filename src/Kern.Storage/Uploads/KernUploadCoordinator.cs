using System.Diagnostics;
using Kern.Core.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Kern.Storage.Uploads;

public interface IKernUploadCoordinator
{
    Task<PresignUploadResult> CreatePresignedUploadAsync(
        PresignUploadRequest request,
        KernUploadPolicy policy,
        CancellationToken cancellationToken = default);

    Task<UploadConfirmationResult> ConfirmUploadAsync(
        Guid uploadId,
        KernUploadPolicy policy,
        string? expectedOwnerId = null,
        CancellationToken cancellationToken = default);

    Task<OrphanUploadCleanupResult> CleanupExpiredAsync(
        int batchSize = 100,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Coordinates direct presigned uploads, existence/size/type/magic-byte confirmation,
/// rejection cleanup, and expired orphan sweeping across <see cref="IKernStorage"/> and <see cref="IPendingUploadStore"/>.
/// </summary>
public sealed class KernUploadCoordinator : IKernUploadCoordinator
{
    private readonly IKernStorage _storage;
    private readonly IPendingUploadStore _pendingUploads;
    private readonly KernStorageOptions _storageOptions;
    private readonly TimeProvider _timeProvider;

    public KernUploadCoordinator(
        IKernStorage storage,
        IPendingUploadStore pendingUploads,
        KernStorageOptions storageOptions,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(pendingUploads);
        ArgumentNullException.ThrowIfNull(storageOptions);

        _storage = storage;
        _pendingUploads = pendingUploads;
        _storageOptions = storageOptions;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<PresignUploadResult> CreatePresignedUploadAsync(
        PresignUploadRequest request,
        KernUploadPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);

        using Activity? activity = KernStorageValidator.StartStorageActivity(_storage.DriverName, "presign_upload");
        try
        {
            (string safeFileName, string extension) = KernUploadBinder.ValidateFileName(request.FileName, policy);
            string contentType = KernUploadBinder.ValidateUploadContentType(request.ContentType, _storageOptions, policy);

            if (!UploadMagicBytes.IsExtensionCompatibleWithContentType(extension, contentType))
            {
                throw new StorageValidationException($"File extension '{extension}' does not match Content-Type '{contentType}'.");
            }

            long maxFileBytes = Math.Min(policy.MaxFileBytes, _storageOptions.MaxUploadBytes);
            if (!policy.AllowEmptyFiles && request.Size <= 0)
            {
                throw new StorageValidationException("Declared upload size must be greater than zero.");
            }

            if (request.Size < 0 || request.Size > maxFileBytes)
            {
                throw new StorageValidationException($"Declared upload size exceeds the maximum allowed size of {maxFileBytes} bytes.");
            }

            IReadOnlyDictionary<string, string> customMetadata = KernStorageValidator.ValidateCustomMetadata(request.CustomMetadata);
            TimeSpan requestedLifetime = request.ExpiresIn ?? policy.PendingUploadLifetime;
            TimeSpan lifetime = KernStorageValidator.ValidateSignedUrlLifetime(requestedLifetime, _storageOptions);

            Guid uploadId = Guid.CreateVersion7();
            string objectKey = KernUploadBinder.BuildSafeObjectKey(safeFileName, uploadId, request.KeyPrefix);

            StorageSignedUrl signedUrl = await _storage.CreateSignedUploadUrlAsync(
                objectKey,
                new StorageSignedUrlOptions
                {
                    ExpiresIn = lifetime,
                    ContentType = contentType,
                },
                cancellationToken);

            DateTimeOffset now = _timeProvider.GetUtcNow();
            PendingUploadRecord record = new(
                UploadId: uploadId,
                ObjectKey: objectKey,
                SafeFileName: safeFileName,
                DeclaredContentType: contentType,
                DeclaredSize: request.Size,
                OwnerId: request.OwnerId,
                Status: PendingUploadStatus.Pending,
                CreatedAt: now,
                ExpiresAt: signedUrl.ExpiresAt,
                ConfirmedAt: null,
                CustomMetadata: customMetadata);

            await _pendingUploads.CreateAsync(record, cancellationToken);

            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "presign_upload", "ok");
            return new PresignUploadResult(
                UploadId: uploadId,
                ObjectKey: objectKey,
                SafeFileName: safeFileName,
                UploadUrl: signedUrl,
                DeclaredSize: request.Size,
                DeclaredContentType: contentType,
                ExpiresAt: signedUrl.ExpiresAt);
        }
        catch (StorageValidationException)
        {
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "presign_upload", "rejected");
            throw;
        }
        catch (Exception)
        {
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "presign_upload", "error");
            throw;
        }
    }

    public async Task<UploadConfirmationResult> ConfirmUploadAsync(
        Guid uploadId,
        KernUploadPolicy policy,
        string? expectedOwnerId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);

        using Activity? activity = KernStorageValidator.StartStorageActivity(_storage.DriverName, "confirm_upload");
        PendingUploadRecord? record = await _pendingUploads.GetAsync(uploadId, cancellationToken);
        if (record is null)
        {
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "not_found");
            return Fail(StatusCodes.Status404NotFound, "uploadId", "Pending upload was not found.");
        }

        if (expectedOwnerId is not null && !string.Equals(record.OwnerId, expectedOwnerId, StringComparison.Ordinal))
        {
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "not_found");
            return Fail(StatusCodes.Status404NotFound, "uploadId", "Pending upload was not found.");
        }

        if (record.Status == PendingUploadStatus.Confirmed)
        {
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "conflict");
            return Fail(StatusCodes.Status409Conflict, "uploadId", "Upload has already been confirmed.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (record.Status != PendingUploadStatus.Pending || record.ExpiresAt <= now)
        {
            if (record.Status == PendingUploadStatus.Pending)
            {
                _ = await _pendingUploads.TryRejectAsync(uploadId, cancellationToken);
                await TryDeleteQuietlyAsync(record.ObjectKey, cancellationToken);
            }

            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "expired");
            return Fail(StatusCodes.Status410Gone, "uploadId", "Pending upload has expired or is no longer active.");
        }

        StorageObjectMetadata? actual = await _storage.GetMetadataAsync(record.ObjectKey, cancellationToken);
        if (actual is null)
        {
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "missing_object");
            return Fail(StatusCodes.Status400BadRequest, "object", "Uploaded object was not found in storage.");
        }

        long maxFileBytes = Math.Min(policy.MaxFileBytes, _storageOptions.MaxUploadBytes);
        if (actual.Size != record.DeclaredSize || actual.Size > maxFileBytes)
        {
            await RejectAndDeleteAsync(record, cancellationToken);
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "size_mismatch");
            return Fail(StatusCodes.Status400BadRequest, "size", "Uploaded object size does not match the declared upload size.");
        }

        string actualContentType;
        try
        {
            actualContentType = KernUploadBinder.ValidateUploadContentType(actual.ContentType, _storageOptions, policy);
        }
        catch (StorageValidationException)
        {
            await RejectAndDeleteAsync(record, cancellationToken);
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "type_mismatch");
            return Fail(StatusCodes.Status400BadRequest, "contentType", "Uploaded object media type is not allowed.");
        }

        if (!string.Equals(actualContentType, record.DeclaredContentType, StringComparison.OrdinalIgnoreCase))
        {
            await RejectAndDeleteAsync(record, cancellationToken);
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "type_mismatch");
            return Fail(StatusCodes.Status400BadRequest, "contentType", "Uploaded object media type does not match the declared media type.");
        }

        if (policy.VerifyMagicBytes)
        {
            await using StorageObject? stored = await _storage.GetAsync(record.ObjectKey, cancellationToken);
            if (stored is null)
            {
                KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "missing_object");
                return Fail(StatusCodes.Status400BadRequest, "object", "Uploaded object was not found in storage.");
            }

            (bool magicOk, string? magicError) = await UploadMagicBytes.ValidateStreamPrefixAsync(
                stored.Content,
                actualContentType,
                cancellationToken);
            if (!magicOk)
            {
                await RejectAndDeleteAsync(record, cancellationToken);
                KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "signature_mismatch");
                return Fail(
                    StatusCodes.Status400BadRequest,
                    "contentType",
                    magicError ?? "Uploaded object content does not match the declared media type.");
            }
        }

        bool transitioned = await _pendingUploads.TryConfirmAsync(uploadId, cancellationToken);
        if (!transitioned)
        {
            KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "conflict");
            return Fail(StatusCodes.Status409Conflict, "uploadId", "Upload could not be confirmed because its status changed.");
        }

        PendingUploadRecord confirmedRecord = record with
        {
            Status = PendingUploadStatus.Confirmed,
            ConfirmedAt = now,
        };

        KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "confirm_upload", "ok", actual.Size);
        return new UploadConfirmationResult(
            Confirmed: true,
            StatusCode: StatusCodes.Status200OK,
            Upload: confirmedRecord,
            Metadata: actual,
            Errors: UploadBindingResult.EmptyErrors);
    }

    public async Task<OrphanUploadCleanupResult> CleanupExpiredAsync(
        int batchSize = 100,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        using Activity? activity = KernStorageValidator.StartStorageActivity(_storage.DriverName, "cleanup_orphans");
        IReadOnlyList<PendingUploadRecord> expired = await _pendingUploads.ClaimExpiredAsync(batchSize, cancellationToken);

        int deleted = 0;
        int failures = 0;

        foreach (PendingUploadRecord orphan in expired)
        {
            try
            {
                if (await _storage.DeleteAsync(orphan.ObjectKey, cancellationToken))
                {
                    deleted++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Swallow per-object deletion errors without leaking keys/URLs so remaining orphans still get swept.
                failures++;
            }
        }

        string outcome = failures > 0 ? "partial_error" : "ok";
        KernStorageValidator.CompleteStorageActivity(activity, _storage.DriverName, "cleanup_orphans", outcome);
        return new OrphanUploadCleanupResult(
            Scanned: expired.Count,
            Expired: expired.Count,
            ObjectsDeleted: deleted,
            DeleteFailures: failures);
    }

    private async Task RejectAndDeleteAsync(PendingUploadRecord record, CancellationToken cancellationToken)
    {
        _ = await _pendingUploads.TryRejectAsync(record.UploadId, cancellationToken);
        await TryDeleteQuietlyAsync(record.ObjectKey, cancellationToken);
    }

    private async Task TryDeleteQuietlyAsync(string objectKey, CancellationToken cancellationToken)
    {
        try
        {
            _ = await _storage.DeleteAsync(objectKey, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort cleanup of rejected or expired objects; orphan sweep handles leftovers.
        }
    }

    private static UploadConfirmationResult Fail(int statusCode, string field, string message) =>
        new(
            Confirmed: false,
            StatusCode: statusCode,
            Upload: null,
            Metadata: null,
            Errors: new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                [field] = [message],
            });
}
