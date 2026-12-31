using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Kern.Core.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Spectre.Console;

namespace Kern.Core.Commands;

/// <summary>
/// Runs all <see cref="KernHealthTags.Ready"/> health checks plus configuration sanity checks
/// and prints redacted results (Rule 14).
/// </summary>
public sealed class DoctorCommand : IKernCommand
{
    private const int _maxArgumentLength = 128;

    public string Name => "doctor";

    public string Description => "Check connectivity and configuration sanity for all backing services";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryParseArguments(context.Arguments, out bool jsonOutput, out string? error))
        {
            string safeError = KernDoctorRedactor.Redact(error);
            if (jsonOutput)
            {
                WriteJsonError(context.Console, safeError);
            }
            else
            {
                context.Console.MarkupLine($"[red]{Markup.Escape(safeError)}[/]");
            }

            return 1;
        }

        KernAppRole role = context.App.Services.GetService<KernRuntimeRole>()?.Role ?? context.Options.Role;
        KernDoctorContext doctorContext = new(
            context.App.Services,
            context.App.Environment,
            context.App.Configuration,
            context.Options,
            role);

        List<DoctorEntry> entries = [];

        HealthCheckService? healthService = context.App.Services.GetService<HealthCheckService>();
        if (healthService is not null)
        {
            HealthReport report = await healthService.CheckHealthAsync(
                static registration => registration.Tags.Contains(KernHealthTags.Ready, StringComparer.OrdinalIgnoreCase),
                cancellationToken);

            foreach (KeyValuePair<string, HealthReportEntry> pair in report.Entries)
            {
                entries.Add(new DoctorEntry(
                    KernDoctorRedactor.Redact(pair.Key, maxLength: 120),
                    "readiness",
                    pair.Value.Status,
                    KernDoctorRedactor.Redact(pair.Value.Description),
                    Math.Round(pair.Value.Duration.TotalMilliseconds, 2)));
            }
        }

        List<IKernDoctorCheck> doctorChecks = [.. CoreDoctorChecks.CreateBuiltIns()];
        doctorChecks.AddRange(context.App.Services.GetServices<IKernDoctorCheck>());

        HashSet<string> seenNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (IKernDoctorCheck check in doctorChecks)
        {
            if (check is null || !seenNames.Add(check.Name))
            {
                continue;
            }

            long started = Stopwatch.GetTimestamp();
            HealthCheckResult result;
            try
            {
                result = await check.CheckAsync(doctorContext, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // Doctor must capture individual check failures and emit a redacted Unhealthy status (Rule 14).
            catch (Exception ex)
#pragma warning restore CA1031
            {
                result = HealthCheckResult.Unhealthy($"Check failed ({ex.GetType().Name}).");
            }

            double durationMs = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 2);
            entries.Add(new DoctorEntry(
                KernDoctorRedactor.Redact(check.Name, maxLength: 120),
                "config",
                result.Status,
                KernDoctorRedactor.Redact(result.Description),
                durationMs));
        }

        entries.Sort(static (left, right) =>
        {
            int bySource = string.Compare(left.Source, right.Source, StringComparison.OrdinalIgnoreCase);
            return bySource != 0
                ? bySource
                : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        });

        HealthStatus overallStatus = ComputeOverallStatus(entries);

        if (jsonOutput)
        {
            WriteJsonReport(context.Console, overallStatus, entries);
        }
        else
        {
            WriteTableReport(context.Console, overallStatus, entries);
        }

        return overallStatus == HealthStatus.Unhealthy ? 1 : 0;
    }

    private static HealthStatus ComputeOverallStatus(IReadOnlyList<DoctorEntry> entries)
    {
        bool hasDegraded = false;
        foreach (DoctorEntry entry in entries)
        {
            if (entry.Status == HealthStatus.Unhealthy)
            {
                return HealthStatus.Unhealthy;
            }

            if (entry.Status == HealthStatus.Degraded)
            {
                hasDegraded = true;
            }
        }

        return hasDegraded ? HealthStatus.Degraded : HealthStatus.Healthy;
    }

    private static void WriteJsonReport(IAnsiConsole console, HealthStatus overallStatus, IReadOnlyList<DoctorEntry> entries)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("status", overallStatus.ToString());
            writer.WriteStartArray("checks");

            foreach (DoctorEntry entry in entries)
            {
                writer.WriteStartObject();
                writer.WriteString("name", entry.Name);
                writer.WriteString("source", entry.Source);
                writer.WriteString("status", entry.Status.ToString());
                writer.WriteString("description", entry.Description);
                writer.WriteNumber("durationMs", entry.DurationMs);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        string json = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        console.Profile.Out.Writer.WriteLine(json);
    }

    private static void WriteJsonError(IAnsiConsole console, string error)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("error", error);
            writer.WriteEndObject();
        }

        string json = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        console.Profile.Out.Writer.WriteLine(json);
    }

    private static void WriteTableReport(IAnsiConsole console, HealthStatus overallStatus, IReadOnlyList<DoctorEntry> entries)
    {
        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Check")
            .AddColumn("Source")
            .AddColumn("Status")
            .AddColumn("Duration")
            .AddColumn("Details");

        foreach (DoctorEntry entry in entries)
        {
            table.AddRow(
                Markup.Escape(entry.Name),
                Markup.Escape(entry.Source),
                FormatStatusBadge(entry.Status),
                string.Create(CultureInfo.InvariantCulture, $"{entry.DurationMs:0.##} ms"),
                Markup.Escape(entry.Description));
        }

        console.Write(table);
        console.MarkupLine($"Overall: {FormatStatusBadge(overallStatus)}");
    }

    private static string FormatStatusBadge(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "[green]Healthy[/]",
        HealthStatus.Degraded => "[yellow]Degraded[/]",
        _ => "[red]Unhealthy[/]",
    };

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out bool jsonOutput,
        out string? error)
    {
        jsonOutput = false;
        error = null;

        foreach (string arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg))
            {
                error = "Blank or whitespace-only arguments are not allowed.";
                return false;
            }

            if (arg.Length > _maxArgumentLength)
            {
                error = $"Argument exceeds maximum length of {_maxArgumentLength} characters.";
                return false;
            }

            if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                if (jsonOutput)
                {
                    error = "Duplicate option '--json'.";
                    return false;
                }

                jsonOutput = true;
                continue;
            }

            error = $"Unknown option or argument '{arg}'.";
            return false;
        }

        return true;
    }

    private sealed record DoctorEntry(
        string Name,
        string Source,
        HealthStatus Status,
        string Description,
        double DurationMs);
}
