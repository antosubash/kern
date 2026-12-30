using System.Collections.ObjectModel;
using System.Globalization;

namespace Kern.Storage;

public sealed record StorageObjectMetadata(
    string Key,
    long Size,
    string ContentType,
    string? ETag,
    DateTimeOffset LastModified,
    IReadOnlyDictionary<string, string> CustomMetadata)
{
    public static IReadOnlyDictionary<string, string> EmptyMetadata { get; } =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
}

public sealed class StoragePutOptions
{
    public string? ContentType { get; set; }

    public long? ContentLength { get; set; }

    public IReadOnlyDictionary<string, string>? CustomMetadata { get; set; }
}

public sealed class StorageObject : IDisposable, IAsyncDisposable
{
    private readonly IDisposable? _owner;
    private bool _disposed;

    public StorageObject(StorageObjectMetadata metadata, Stream content, IDisposable? owner = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(content);

        Metadata = metadata;
        Content = content;
        _owner = owner;
    }

    public StorageObjectMetadata Metadata { get; }

    public Stream Content { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Content.Dispose();
        _owner?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await Content.DisposeAsync();
        if (_owner is IAsyncDisposable asyncOwner)
        {
            await asyncOwner.DisposeAsync();
        }
        else
        {
            _owner?.Dispose();
        }
    }
}

public sealed class StorageSignedUrlOptions
{
    public TimeSpan? ExpiresIn { get; set; }

    public string? ContentType { get; set; }

    public string? DownloadFileName { get; set; }
}

public sealed record StorageSignedUrl(
    Uri Url,
    DateTimeOffset ExpiresAt,
    string Method)
{
    /// <summary>
    /// Formats a redacted representation that omits query strings and signature tokens (Rule 14).
    /// </summary>
    public override string ToString()
    {
        string redactedUrl = KernStorageValidator.FormatRedactedUri(Url);
        return $"StorageSignedUrl {{ Method = {Method}, Url = {redactedUrl}, ExpiresAt = {ExpiresAt.ToString("O", CultureInfo.InvariantCulture)} }}";
    }
}

/// <summary>
/// Thrown when a storage operation violates configured security or validation constraints
/// (such as path traversal, disallowed content type, oversized upload, or invalid signed URL lifetime).
/// </summary>
public sealed class StorageValidationException : Exception
{
    public StorageValidationException()
    {
    }

    public StorageValidationException(string message)
        : base(message)
    {
    }

    public StorageValidationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
