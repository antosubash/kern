using System.Globalization;
using System.Text;
using System.Text.Json;
using Kern.Core.Health;
using Spectre.Console;

namespace Kern.LoadTest;

public static class LoadTestReportWriter
{
    private const int _maxRedactedLength = 500;
    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static LoadTestReport Sanitize(LoadTestReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        LoadTestScenarioResult[] sanitizedScenarios = report.Scenarios
            .Select(static s => s with
            {
                Name = RedactText(s.Name),
                Status = RedactText(s.Status),
                Unit = RedactText(s.Unit),
                Notes = RedactText(s.Notes),
            })
            .ToArray();

        return report with
        {
            Mode = RedactText(report.Mode),
            Backplane = RedactText(report.Backplane),
            Environment = report.Environment with
            {
                DotNetVersion = RedactText(report.Environment.DotNetVersion),
                OsDescription = RedactText(report.Environment.OsDescription),
                Architecture = RedactText(report.Environment.Architecture),
            },
            Scenarios = sanitizedScenarios,
        };
    }

    public static string ToMarkdown(LoadTestReport report)
    {
        LoadTestReport safe = Sanitize(report);
        StringBuilder sb = new();
        sb.AppendLine("### Multi-Node Load Test Results");
        sb.AppendLine();
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"Mode: `{safe.Mode}` | Topology: {safe.WebNodeCount} web node(s), worker: {(safe.HasWorkerNode ? "yes" : "external")} | Backplane: `{safe.Backplane}` | Runtime: `{safe.Environment.DotNetVersion}` ({safe.Environment.OsDescription}, {safe.Environment.Architecture}, {safe.Environment.ProcessorCount} CPU)");
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"Parameters: duration `{safe.Parameters.DurationSeconds}s`, warmup `{safe.Parameters.WarmupSeconds}s`, concurrency `{safe.Parameters.Concurrency}`, realtime clients `{safe.Parameters.RealtimeClients}`, queue jobs `{safe.Parameters.QueueJobs}` | Result: **{(safe.Passed ? "PASSED" : "FAILED")}** ({safe.TotalDurationMs:F0} ms)");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Status | Ops | Throughput | p50 | p95 | p99 | Errors | Notes |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |");

        foreach (LoadTestScenarioResult s in safe.Scenarios)
        {
            string notes = EscapeMarkdownCell(s.Notes);
            if (string.Equals(s.Status, "skipped", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"| `{EscapeMarkdownCell(s.Name)}` | `{EscapeMarkdownCell(s.Status)}` | 0 | — | — | — | — | 0 | {notes} |");
                continue;
            }

            string throughput = string.Create(CultureInfo.InvariantCulture, $"{s.Throughput:F1} {s.Unit}");
            string deliverySuffix = s.DeliveryRatio is double ratio
                ? string.Create(CultureInfo.InvariantCulture, $" ({ratio * 100.0:F1}% delivered)")
                : string.Empty;

            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"| `{EscapeMarkdownCell(s.Name)}` | `{EscapeMarkdownCell(s.Status)}` | {s.Operations} | {throughput} | {s.P50Ms:F1} ms | {s.P95Ms:F1} ms | {s.P99Ms:F1} ms | {s.Errors} | {notes}{EscapeMarkdownCell(deliverySuffix)} |");
        }

        return sb.ToString();
    }

    public static string ToJson(LoadTestReport report)
    {
        LoadTestReport safe = Sanitize(report);
        return JsonSerializer.Serialize(safe, _jsonOptions);
    }

    public static void WriteConsoleTable(IAnsiConsole console, LoadTestReport report)
    {
        ArgumentNullException.ThrowIfNull(console);
        LoadTestReport safe = Sanitize(report);

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold]Kern Multi-Node Load Test Results[/]")
            .AddColumn("Scenario")
            .AddColumn("Status")
            .AddColumn(new TableColumn("Ops").RightAligned())
            .AddColumn(new TableColumn("Throughput").RightAligned())
            .AddColumn(new TableColumn("p50").RightAligned())
            .AddColumn(new TableColumn("p95").RightAligned())
            .AddColumn(new TableColumn("p99").RightAligned())
            .AddColumn(new TableColumn("Errors").RightAligned())
            .AddColumn("Notes");

        foreach (LoadTestScenarioResult s in safe.Scenarios)
        {
            string statusMarkup = s.Status switch
            {
                "passed" => "[green]passed[/]",
                "skipped" => "[yellow]skipped[/]",
                _ => "[red]failed[/]",
            };

            if (string.Equals(s.Status, "skipped", StringComparison.OrdinalIgnoreCase))
            {
                table.AddRow(
                    Markup.Escape(s.Name),
                    statusMarkup,
                    "0",
                    "—",
                    "—",
                    "—",
                    "—",
                    "0",
                    Markup.Escape(s.Notes));
                continue;
            }

            string throughput = string.Create(CultureInfo.InvariantCulture, $"{s.Throughput:F1} {s.Unit}");
            string notes = s.DeliveryRatio is double ratio
                ? string.Create(CultureInfo.InvariantCulture, $"{s.Notes} ({ratio * 100.0:F1}% delivered)")
                : s.Notes;

            table.AddRow(
                Markup.Escape(s.Name),
                statusMarkup,
                s.Operations.ToString(CultureInfo.InvariantCulture),
                Markup.Escape(throughput),
                string.Create(CultureInfo.InvariantCulture, $"{s.P50Ms:F1} ms"),
                string.Create(CultureInfo.InvariantCulture, $"{s.P95Ms:F1} ms"),
                string.Create(CultureInfo.InvariantCulture, $"{s.P99Ms:F1} ms"),
                s.Errors.ToString(CultureInfo.InvariantCulture),
                Markup.Escape(notes));
        }

        console.Write(table);
        console.MarkupLine(
            safe.Passed
                ? "[green]PASS[/]: all executed load test scenarios completed cleanly."
                : "[red]FAIL[/]: one or more load test scenarios reported errors or failed assertions.");
    }

    public static async Task WriteOutputsAsync(
        LoadTestReport report,
        string? markdownOutPath,
        string? jsonOutPath,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(markdownOutPath))
        {
            EnsureParentDirectory(markdownOutPath);
            await File.WriteAllTextAsync(markdownOutPath, ToMarkdown(report), _utf8NoBom, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(jsonOutPath))
        {
            EnsureParentDirectory(jsonOutPath);
            await File.WriteAllTextAsync(jsonOutPath, ToJson(report), _utf8NoBom, cancellationToken);
        }
    }

    private static string RedactText(string? value) =>
        KernDoctorRedactor.Redact(value, maxLength: _maxRedactedLength);

    private static string EscapeMarkdownCell(string value) =>
        value
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal);

    private static void EnsureParentDirectory(string path)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
