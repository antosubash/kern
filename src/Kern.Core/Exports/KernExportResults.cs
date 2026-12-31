using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Kern.Core.Exports;

/// <summary>
/// Constant-memory streaming writers for CSV and NDJSON exports shared by HTTP responses and background storage jobs.
/// </summary>
public static class KernExportWriters
{
    private static readonly Encoding _utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Encoding _utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    private static readonly JsonSerializerOptions _defaultNdjsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<long> WriteCsvAsync<T>(
        Stream destination,
        IAsyncEnumerable<T> rows,
        IReadOnlyList<KernExportColumn<T>> columns,
        KernCsvExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);

        if (columns.Count == 0)
        {
            throw new ArgumentException("CSV export requires at least one column.", nameof(columns));
        }

        KernCsvExportOptions effective = options ?? new KernCsvExportOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(effective.FlushEveryRows);

        Encoding encoding = effective.IncludeUtf8Bom ? _utf8WithBom : _utf8NoBom;
        await using StreamWriter writer = new(destination, encoding, bufferSize: 16_384, leaveOpen: true);
        StringBuilder rowBuilder = new(256);

        if (effective.IncludeHeader)
        {
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0)
                {
                    rowBuilder.Append(',');
                }

                KernCsvFormatter.AppendCell(rowBuilder, columns[i].Header, effective.NeutralizeFormulas);
            }

            rowBuilder.Append("\r\n");
            await writer.WriteAsync(rowBuilder, cancellationToken);
        }

        long count = 0;
        await foreach (T row in rows.WithCancellation(cancellationToken))
        {
            rowBuilder.Clear();
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0)
                {
                    rowBuilder.Append(',');
                }

                KernCsvFormatter.AppendCell(rowBuilder, columns[i].Selector(row), effective.NeutralizeFormulas);
            }

            rowBuilder.Append("\r\n");
            await writer.WriteAsync(rowBuilder, cancellationToken);
            count++;

            if (count % effective.FlushEveryRows == 0)
            {
                await writer.FlushAsync(cancellationToken);
            }
        }

        await writer.FlushAsync(cancellationToken);
        return count;
    }

    public static async Task<long> WriteNdjsonAsync<T>(
        Stream destination,
        IAsyncEnumerable<T> rows,
        JsonSerializerOptions? jsonOptions = null,
        int flushEveryRows = 256,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(flushEveryRows);

        JsonSerializerOptions effectiveJson = jsonOptions ?? _defaultNdjsonOptions;
        long count = 0;
        byte[] newline = [(byte)'\n'];

        await foreach (T row in rows.WithCancellation(cancellationToken))
        {
            await JsonSerializer.SerializeAsync(destination, row, effectiveJson, cancellationToken);
            await destination.WriteAsync(newline, cancellationToken);
            count++;

            if (count % flushEveryRows == 0)
            {
                await destination.FlushAsync(cancellationToken);
            }
        }

        await destination.FlushAsync(cancellationToken);
        return count;
    }

    internal static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> source)
    {
        foreach (T item in source)
        {
            yield return item;
        }

        await Task.CompletedTask;
    }
}

/// <summary>
/// Minimal API <see cref="IResult"/> factories for constant-memory streaming CSV and NDJSON downloads.
/// </summary>
public static class KernExportResults
{
    public static IResult Csv<T>(
        IAsyncEnumerable<T> rows,
        IReadOnlyList<KernExportColumn<T>> columns,
        string fileName,
        KernCsvExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new ArgumentException("CSV export requires at least one column.", nameof(columns));
        }

        string safeFileName = KernCsvFormatter.ValidateFileName(fileName);
        return new StreamingCsvResult<T>(rows, columns, safeFileName, options ?? new KernCsvExportOptions());
    }

    public static IResult Csv<T>(
        IEnumerable<T> rows,
        IReadOnlyList<KernExportColumn<T>> columns,
        string fileName,
        KernCsvExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return Csv(KernExportWriters.ToAsyncEnumerable(rows), columns, fileName, options);
    }

    public static IResult Ndjson<T>(
        IAsyncEnumerable<T> rows,
        string fileName,
        JsonSerializerOptions? jsonOptions = null,
        int flushEveryRows = 256)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(flushEveryRows);
        string safeFileName = KernCsvFormatter.ValidateFileName(fileName);
        return new StreamingNdjsonResult<T>(rows, safeFileName, jsonOptions, flushEveryRows);
    }

    public static IResult Ndjson<T>(
        IEnumerable<T> rows,
        string fileName,
        JsonSerializerOptions? jsonOptions = null,
        int flushEveryRows = 256)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return Ndjson(KernExportWriters.ToAsyncEnumerable(rows), fileName, jsonOptions, flushEveryRows);
    }

    private sealed class StreamingCsvResult<T>(
        IAsyncEnumerable<T> rows,
        IReadOnlyList<KernExportColumn<T>> columns,
        string fileName,
        KernCsvExportOptions options) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "text/csv; charset=utf-8";
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";

            await KernExportWriters.WriteCsvAsync(
                httpContext.Response.Body,
                rows,
                columns,
                options,
                httpContext.RequestAborted);
        }
    }

    private sealed class StreamingNdjsonResult<T>(
        IAsyncEnumerable<T> rows,
        string fileName,
        JsonSerializerOptions? jsonOptions,
        int flushEveryRows) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/x-ndjson; charset=utf-8";
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";

            await KernExportWriters.WriteNdjsonAsync(
                httpContext.Response.Body,
                rows,
                jsonOptions,
                flushEveryRows,
                httpContext.RequestAborted);
        }
    }
}
