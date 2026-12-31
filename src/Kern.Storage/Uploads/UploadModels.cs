using System.Collections.ObjectModel;
using Microsoft.AspNetCore.Http;

namespace Kern.Storage.Uploads;

public enum PendingUploadStatus
{
    Pending = 0,
    Confirmed = 1,
    Expired = 2,
    Rejected = 3,
}

public sealed class KernUploadPolicy
{
    public const int DefaultMaxFiles = 1;
    public const int MaxAllowedFiles = 20;
    public const int DefaultMaxFieldLength = 256;
    public const string DefaultFileFieldName = "file";
    public const string AntiforgeryTokenFieldName = "__RequestVerificationToken";

    public static IReadOnlyCollection<string> DefaultAllowedExtensions { get; } =
    [
        ".png",
        ".jpg",
        ".jpeg",
        ".webp",
        ".gif",
        ".pdf",
        ".txt",
        ".csv",
        ".json",
    ];

    public long MaxFileBytes { get; set; } = KernStorageOptions.DefaultMaxUploadBytes;

    public int MaxFiles { get; set; } = DefaultMaxFiles;

    public int MaxFieldLength { get; set; } = DefaultMaxFieldLength;

    public bool RequireAtLeastOneFile { get; set; } = true;

    public bool AllowEmptyFiles { get; set; }

    public bool AllowAntiforgeryTokenField { get; set; } = true;

    public bool VerifyMagicBytes { get; set; } = true;

    public TimeSpan PendingUploadLifetime { get; set; } = TimeSpan.FromMinutes(15);

    public ISet<string> AllowedExtensions { get; } =
        new HashSet<string>(DefaultAllowedExtensions, StringComparer.OrdinalIgnoreCase);

    public ISet<string> AllowedContentTypes { get; } =
        new HashSet<string>(KernStorageOptions.DefaultAllowedContentTypes, StringComparer.OrdinalIgnoreCase);

    public ISet<string> AllowedFileFields { get; } =
        new HashSet<string>([DefaultFileFieldName], StringComparer.Ordinal);

    public ISet<string> AllowedFormFields { get; } =
        new HashSet<string>(StringComparer.Ordinal);

    public static KernUploadPolicy CreateDefault(KernStorageOptions storageOptions)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);

        KernUploadPolicy policy = new()
        {
            MaxFileBytes = storageOptions.MaxUploadBytes,
            PendingUploadLifetime = storageOptions.DefaultSignedUrlLifetime,
        };

        policy.AllowedContentTypes.Clear();
        foreach (string contentType in storageOptions.AllowedContentTypes)
        {
            policy.AllowedContentTypes.Add(contentType);
        }

        return policy;
    }
}

public sealed record ValidatedUploadFile(
    string FieldName,
    IFormFile File,
    string SafeFileName,
    string Extension,
    string ContentType,
    long Size);

public sealed record UploadBindingResult(
    bool IsValid,
    IReadOnlyList<ValidatedUploadFile> Files,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyDictionary<string, string[]> Errors)
{
    public static IReadOnlyList<ValidatedUploadFile> EmptyFiles { get; } = [];

    public static IReadOnlyDictionary<string, string> EmptyFields { get; } =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    public static IReadOnlyDictionary<string, string[]> EmptyErrors { get; } =
        new ReadOnlyDictionary<string, string[]>(new Dictionary<string, string[]>(StringComparer.Ordinal));
}

public sealed record PendingUploadRecord(
    Guid UploadId,
    string ObjectKey,
    string SafeFileName,
    string DeclaredContentType,
    long DeclaredSize,
    string? OwnerId,
    PendingUploadStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConfirmedAt,
    IReadOnlyDictionary<string, string> CustomMetadata);

public sealed record PresignUploadRequest(
    string FileName,
    string ContentType,
    long Size,
    string? KeyPrefix = null,
    string? OwnerId = null,
    TimeSpan? ExpiresIn = null,
    IReadOnlyDictionary<string, string>? CustomMetadata = null);

public sealed record PresignUploadResult(
    Guid UploadId,
    string ObjectKey,
    string SafeFileName,
    StorageSignedUrl UploadUrl,
    long DeclaredSize,
    string DeclaredContentType,
    DateTimeOffset ExpiresAt)
{
    /// <summary>
    /// Redacts the signed upload URL query string and signature tokens (Rule 14).
    /// </summary>
    public override string ToString() =>
        $"PresignUploadResult {{ UploadId = {UploadId:D}, SafeFileName = {SafeFileName}, UploadUrl = {UploadUrl}, DeclaredSize = {DeclaredSize}, DeclaredContentType = {DeclaredContentType}, ExpiresAt = {ExpiresAt:O} }}";
}

public sealed record UploadConfirmationResult(
    bool Confirmed,
    int StatusCode,
    PendingUploadRecord? Upload,
    StorageObjectMetadata? Metadata,
    IReadOnlyDictionary<string, string[]> Errors);

public sealed record OrphanUploadCleanupResult(
    int Scanned,
    int Expired,
    int ObjectsDeleted,
    int DeleteFailures);
