using System.Text.Json;
using Kern.Core.Exports;

namespace Kern.Storage.Exports;

/// <summary>
/// Result returned when streaming a background export into <see cref="IKernStorage"/>.
/// </summary>
public sealed record StoredExportResult(
    string Key,
    long RowCount,
    long SizeBytes,
    StorageSignedUrl DownloadUrl);

/// <summary>
/// Extensions on <see cref="IKernStorage"/> for streaming large CSV and NDJSON exports
/// directly into object storage (typically from a <c>Kern.Jobs</c> worker) with constant memory usage.
/// </summary>
public static class KernStorageExportExtensions
{
    public static async Task<StoredExportResult> ExportCsvToStorageAsync<T>(
        this IKernStorage storage,
        string key,
        IAsyncEnumerable<T> rows,
        IReadOnlyList<KernExportColumn<T>> columns,
        TimeSpan signedUrlLifetime,
        KernCsvExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);

        string tempPath = Path.Combine(Path.GetTempPath(), $"kern-export-{Guid.NewGuid():N}.csv");
        await using FileStream stream = new(
            tempPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 16_384,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        long rowCount = await KernExportWriters.WriteCsvAsync(stream, rows, columns, options, cancellationToken);
        long sizeBytes = stream.Length;
        stream.Position = 0;

        await storage.PutAsync(
            key,
            stream,
            new StoragePutOptions { ContentType = "text/csv", ContentLength = sizeBytes },
            cancellationToken);
        StorageSignedUrl downloadUrl = await storage.CreateSignedDownloadUrlAsync(
            key,
            new StorageSignedUrlOptions { ExpiresIn = signedUrlLifetime },
            cancellationToken);

        return new StoredExportResult(key, rowCount, sizeBytes, downloadUrl);
    }

    public static async Task<StoredExportResult> ExportNdjsonToStorageAsync<T>(
        this IKernStorage storage,
        string key,
        IAsyncEnumerable<T> rows,
        TimeSpan signedUrlLifetime,
        JsonSerializerOptions? jsonOptions = null,
        int flushEveryRows = 256,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(rows);

        string tempPath = Path.Combine(Path.GetTempPath(), $"kern-export-{Guid.NewGuid():N}.ndjson");
        await using FileStream stream = new(
            tempPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 16_384,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        long rowCount = await KernExportWriters.WriteNdjsonAsync(stream, rows, jsonOptions, flushEveryRows, cancellationToken);
        long sizeBytes = stream.Length;
        stream.Position = 0;

        await storage.PutAsync(
            key,
            stream,
            new StoragePutOptions { ContentType = "application/x-ndjson", ContentLength = sizeBytes },
            cancellationToken);
        StorageSignedUrl downloadUrl = await storage.CreateSignedDownloadUrlAsync(
            key,
            new StorageSignedUrlOptions { ExpiresIn = signedUrlLifetime },
            cancellationToken);

        return new StoredExportResult(key, rowCount, sizeBytes, downloadUrl);
    }
}
