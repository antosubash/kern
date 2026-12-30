using System.Globalization;
using System.Text.Json;
using Spectre.Console;

namespace Kern.Verify.Commands;

public static class VerifyReportWriter
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static void WriteJson(IAnsiConsole console, VerifyReport report)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(report);

        string json = JsonSerializer.Serialize(report, _jsonOptions);
        console.Profile.Out.Writer.WriteLine(json);
    }

    public static void WriteListJson(IAnsiConsole console, IReadOnlyList<IKernVerifier> verifiers)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(verifiers);

        var items = verifiers.Select(static v => new
        {
            v.Feature,
            v.Name,
            v.Description,
            Category = v.Category.ToString(),
        });

        console.Profile.Out.Writer.WriteLine(JsonSerializer.Serialize(items, _jsonOptions));
    }

    public static void WriteListConsole(IAnsiConsole console, IReadOnlyList<IKernVerifier> verifiers)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(verifiers);

        if (verifiers.Count == 0)
        {
            console.MarkupLine("[grey]No verifiers registered.[/]");
            return;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Feature")
            .AddColumn("Name")
            .AddColumn("Category")
            .AddColumn("Description");

        foreach (IKernVerifier verifier in verifiers)
        {
            table.AddRow(
                Markup.Escape(verifier.Feature),
                Markup.Escape(verifier.Name),
                Markup.Escape(verifier.Category.ToString()),
                Markup.Escape(verifier.Description));
        }

        console.Write(table);
    }

    public static void WriteConsole(IAnsiConsole console, VerifyReport report)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(report);

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Status")
            .AddColumn("Feature")
            .AddColumn("Check")
            .AddColumn("Time")
            .AddColumn("Message");

        foreach (VerifyCheckReport check in report.Checks)
        {
            string statusBadge = check.Status switch
            {
                VerifyStatus.Passed => "[green]PASS[/]",
                VerifyStatus.Failed => "[bold red]FAIL[/]",
                _ => "[yellow]SKIP[/]",
            };

            string duration = string.Format(CultureInfo.InvariantCulture, "{0:0.#} ms", check.DurationMs);
            table.AddRow(
                statusBadge,
                Markup.Escape(check.Feature),
                Markup.Escape(check.Name),
                Markup.Escape(duration),
                Markup.Escape(check.Message));
        }

        console.Write(table);

        foreach (VerifyCheckReport check in report.Checks)
        {
            if (check.MatrixCells is { Count: > 0 })
            {
                WriteAuthMatrixTable(console, check.MatrixCells);
            }
        }

        string headerText = report.Passed ? " Verification Passed " : " Verification Failed ";
        Color borderColor = report.Passed ? Color.Green : Color.Red;
        string summaryLine = string.Format(
            CultureInfo.InvariantCulture,
            "Target: [bold]{0}[/] | Passed: [green]{1}[/] | Failed: [red]{2}[/] | Skipped: [yellow]{3}[/] | Total: {4} ({5:0.#} ms)",
            Markup.Escape(report.Target),
            report.Summary.Passed,
            report.Summary.Failed,
            report.Summary.Skipped,
            report.Summary.Total,
            report.Summary.DurationMs);

        Panel panel = new(new Markup(summaryLine))
        {
            Header = new PanelHeader(headerText),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(borderColor),
            Padding = new Padding(1, 0, 1, 0),
        };

        console.Write(panel);
    }

    private static void WriteAuthMatrixTable(IAnsiConsole console, IReadOnlyList<VerifyAuthMatrixCellResult> cells)
    {
        Table matrixTable = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold]Endpoint Auth & Role Matrix[/]")
            .AddColumn("Result")
            .AddColumn("Endpoint")
            .AddColumn("Persona")
            .AddColumn("Expected")
            .AddColumn("Actual")
            .AddColumn("Reason");

        foreach (VerifyAuthMatrixCellResult cell in cells)
        {
            string badge = cell.Passed ? "[green]PASS[/]" : "[bold red]FAIL[/]";
            string actual = cell.ActualStatus.HasValue
                ? cell.ActualStatus.Value.ToString(CultureInfo.InvariantCulture)
                : "-";

            matrixTable.AddRow(
                badge,
                Markup.Escape($"{cell.Method} {cell.Pattern}"),
                Markup.Escape(cell.Persona),
                Markup.Escape(cell.Expected),
                Markup.Escape(actual),
                Markup.Escape(cell.Reason));
        }

        console.Write(matrixTable);
    }
}
