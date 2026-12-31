namespace Kern.Storage;

public enum KernStorageDriver
{
    InMemory = 0,
    Local = 1,
    S3 = 2,
}

public sealed class KernStorageOptions
{
    public const long DefaultMaxUploadBytes = 10L * 1024 * 1024;

    public static IReadOnlyCollection<string> DefaultAllowedContentTypes { get; } =
    [
        "application/octet-stream",
        "application/json",
        "application/x-ndjson",
        "application/pdf",
        "text/plain",
        "text/csv",
        "image/png",
        "image/jpeg",
        "image/webp",
        "image/gif",
    ];

    public KernStorageDriver? Driver { get; set; }

    public KernS3StorageOptions? S3 { get; set; }

    public string? LocalRootPath { get; set; }

    public Uri? LocalSignedUrlBaseUri { get; set; }

    public string? SigningSecret { get; set; }

    public string? KeyPrefix { get; set; }

    public long MaxUploadBytes { get; set; } = DefaultMaxUploadBytes;

    public ISet<string> AllowedContentTypes { get; } =
        new HashSet<string>(DefaultAllowedContentTypes, StringComparer.OrdinalIgnoreCase);

    public TimeSpan DefaultSignedUrlLifetime { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan MaxSignedUrlLifetime { get; set; } = TimeSpan.FromHours(24);

    public string? PostgresConnectionString { get; set; }

    public bool RegisterHealthCheck { get; set; } = true;

    public KernStorageOptions UseS3(Action<KernS3StorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        KernS3StorageOptions s3 = S3 ?? new KernS3StorageOptions();
        configure(s3);
        S3 = s3;
        Driver = KernStorageDriver.S3;
        return this;
    }

    public KernStorageOptions UseLocal(string rootPath)
    {
        LocalRootPath = rootPath;
        Driver = KernStorageDriver.Local;
        return this;
    }

    public KernStorageOptions UseInMemory()
    {
        Driver = KernStorageDriver.InMemory;
        return this;
    }

    internal KernStorageDriver ResolveDriver()
    {
        if (Driver.HasValue)
        {
            return Driver.Value;
        }

        if (S3 is not null)
        {
            return KernStorageDriver.S3;
        }

        if (!string.IsNullOrWhiteSpace(LocalRootPath))
        {
            return KernStorageDriver.Local;
        }

        return KernStorageDriver.InMemory;
    }
}

public sealed class KernS3StorageOptions
{
    public string Bucket { get; set; } = string.Empty;

    public string Region { get; set; } = "us-east-1";

    public Uri? ServiceUrl { get; set; }

    public string? AccessKeyId { get; set; }

    public string? SecretAccessKey { get; set; }

    public bool ForcePathStyle { get; set; }

    public bool DisablePayloadSigning { get; set; }
}
