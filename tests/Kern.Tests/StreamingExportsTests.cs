using System.Net;
using System.Text;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Exports;
using Kern.Playground.Bootstrap;
using Kern.Storage;
using Kern.Storage.Drivers;
using Kern.Storage.Exports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Kern.Tests;

public sealed class StreamingExportsTests
{
    private sealed record ExportRow(int Id, string Name, string Note);

    [Fact]
    public void Validation_RejectsInvalidFileNamesAndEmptyColumns()
    {
        Assert.Throws<ArgumentException>(() => KernCsvFormatter.ValidateFileName(""));
        Assert.Throws<ArgumentException>(() => KernCsvFormatter.ValidateFileName("../evil.csv"));
        Assert.Throws<ArgumentException>(() => KernCsvFormatter.ValidateFileName("bad\"quote.csv"));
        Assert.Throws<ArgumentException>(() => KernCsvFormatter.ValidateFileName("bad\nline.csv"));
        Assert.Throws<ArgumentException>(() => KernExportResults.Csv<ExportRow>([], [], "empty.csv"));
    }

    [Fact]
    public async Task CsvWriter_EscapesRfc4180AndNeutralizesFormulaInjectionByDefault()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ExportRow[] rows =
        [
            new(1, "Plain", "Hello, \"world\"\nline2"),
            new(2, "=CMD|' /C calc'!A0", "+SUM(1,2)"),
            new(3, "-2+3", "@HYPERLINK(\"http://evil\")"),
        ];

        KernExportColumn<ExportRow>[] cols =
        [
            new("Id", static r => r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("Name", static r => r.Name),
            new("Note", static r => r.Note),
        ];

        await using MemoryStream ms = new();
        long written = await KernExportWriters.WriteCsvAsync(ms, ToAsync(rows), cols, cancellationToken: ct);
        Assert.Equal(3, written);

        string csv = Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("Id,Name,Note\r\n", csv, StringComparison.Ordinal);
        Assert.Contains("\"Hello, \"\"world\"\"\nline2\"", csv, StringComparison.Ordinal);
        Assert.Contains("\"'=CMD|' /C calc'!A0\"", csv, StringComparison.Ordinal);
        Assert.Contains("\"'+SUM(1,2)\"", csv, StringComparison.Ordinal);
        Assert.Contains("\"'-2+3\"", csv, StringComparison.Ordinal);
        Assert.Contains("\"'@HYPERLINK(\"\"http://evil\"\")\"", csv, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StorageExportExtensions_StreamCsvAndNdjsonToStorageWithSignedUrl()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernStorageOptions storageOpts = new()
        {
            Driver = KernStorageDriver.InMemory,
            SigningSecret = "test-storage-signing-secret-0123456789abcdef",
        };
        InMemoryStorage storage = new(storageOpts, TimeProvider.System);

        ExportRow[] rows = [new(1, "Alpha", "ok"), new(2, "=1+1", "formula")];
        KernExportColumn<ExportRow>[] cols =
        [
            new("Id", static r => r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("Name", static r => r.Name),
        ];

        StoredExportResult csvResult = await storage.ExportCsvToStorageAsync(
            "exports/test.csv",
            ToAsync(rows),
            cols,
            TimeSpan.FromMinutes(10),
            cancellationToken: ct);

        Assert.Equal(2, csvResult.RowCount);
        Assert.True(csvResult.SizeBytes > 0);
        Assert.True(await storage.ExistsAsync("exports/test.csv", ct));
        Assert.NotNull(csvResult.DownloadUrl.Url);

        StoredExportResult ndjsonResult = await storage.ExportNdjsonToStorageAsync(
            "exports/test.ndjson",
            ToAsync(rows),
            TimeSpan.FromMinutes(10),
            cancellationToken: ct);

        Assert.Equal(2, ndjsonResult.RowCount);
        Assert.True(await storage.ExistsAsync("exports/test.ndjson", ct));
    }

    [Fact]
    public async Task Playground_ExportCsvAndNdjsonEndpoints_StreamValidContentAndHeaders()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create(databaseConnectionString: null, redisConnectionString: null, redisKeyPrefix: null);
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static builder => builder.WebHost.UseTestServer();

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        HttpResponseMessage csvResp = await client.GetAsync(new Uri("/api/tasks/export.csv", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, csvResp.StatusCode);
        Assert.Equal("text/csv", csvResp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", csvResp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("tasks.csv", csvResp.Content.Headers.ContentDisposition?.ToString() ?? "", StringComparison.Ordinal);
        string csvBody = await csvResp.Content.ReadAsStringAsync(ct);
        Assert.StartsWith("Id,Title,Notes,Done,CreatedAt\r\n", csvBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ownerId", csvBody, StringComparison.OrdinalIgnoreCase);

        HttpResponseMessage ndjsonResp = await client.GetAsync(new Uri("/api/tasks/export.ndjson", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, ndjsonResp.StatusCode);
        Assert.Equal("application/x-ndjson", ndjsonResp.Content.Headers.ContentType?.MediaType);
        string ndjsonBody = await ndjsonResp.Content.ReadAsStringAsync(ct);
        string[] lines = ndjsonBody.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(lines);
        using JsonDocument firstLine = JsonDocument.Parse(lines[0]);
        Assert.True(firstLine.RootElement.TryGetProperty("title", out _));
    }

    private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
    {
        foreach (T item in items)
        {
            yield return item;
        }

        await Task.CompletedTask;
    }
}
