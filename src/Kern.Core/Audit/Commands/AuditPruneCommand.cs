using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Audit.Commands;

/// <summary>
/// Prunes audit events older than the configured retention period or explicit <c>--older-than</c> duration.
/// Requires <c>--force</c> to perform destructive deletion (Rule 11).
/// </summary>
public sealed class AuditPruneCommand : IKernCommand
{
    public string Name => "audit:prune";

    public string Description => "Prune expired audit trail events";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out TimeSpan? olderThan, out bool force, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernAuditLog? auditLog = context.App.Services.GetService<IKernAuditLog>();
        KernAuditOptions? options = context.App.Services.GetService<KernAuditOptions>();
        if (auditLog is null || options is null)
        {
            Panel warning = new Panel("[yellow]Kern audit trail is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("audit:prune");

            context.Console.Write(warning);
            return 1;
        }

        TimeSpan effectiveRetention = olderThan ?? options.RetentionPeriod;
        if (!force)
        {
            context.Console.MarkupLine(
                $"[yellow]{Markup.Escape($"Refusing to prune audit events older than {FormatDuration(effectiveRetention)} without '--force'.")}[/]");
            return 1;
        }

        long removed = await auditLog.PruneAsync(effectiveRetention, cancellationToken);
        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Pruned {removed} audit event(s) older than {FormatDuration(effectiveRetention)}.")}[/]");
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out TimeSpan? olderThan,
        out bool force,
        out string? error)
    {
        olderThan = null;
        force = false;
        error = null;
        bool olderThanSpecified = false;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--force", StringComparison.Ordinal))
            {
                if (force)
                {
                    error = "Option '--force' may only be specified once.";
                    return false;
                }

                force = true;
            }
            else if (string.Equals(arg, "--older-than", StringComparison.Ordinal) ||
                     arg.StartsWith("--older-than=", StringComparison.Ordinal))
            {
                if (olderThanSpecified)
                {
                    error = "Option '--older-than' may only be specified once.";
                    return false;
                }

                string raw;
                if (string.Equals(arg, "--older-than", StringComparison.Ordinal))
                {
                    if (i + 1 >= args.Count)
                    {
                        error = "Missing value for '--older-than'. Usage: audit:prune [--older-than <Nd|Nh|Nm>] --force.";
                        return false;
                    }

                    i++;
                    raw = args[i];
                }
                else
                {
                    raw = arg["--older-than=".Length..];
                }

                if (!TryParseDuration(raw, out TimeSpan parsed))
                {
                    error = $"Invalid duration '{raw}'. Expected positive duration like '90d', '24h', or '30m'.";
                    return false;
                }

                olderThan = parsed;
                olderThanSpecified = true;
            }
            else
            {
                error = $"Unknown option or argument '{arg}'. Usage: audit:prune [--older-than <Nd|Nh|Nm>] --force.";
                return false;
            }
        }

        return true;
    }

    private static bool TryParseDuration(string raw, out TimeSpan duration)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length < 2)
        {
            return false;
        }

        char unit = raw[^1];
        string numberPart = raw[..^1];
        if (!int.TryParse(numberPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value <= 0)
        {
            return false;
        }

        switch (unit)
        {
            case 'd':
            case 'D':
                if (value > 3650)
                {
                    return false;
                }

                duration = TimeSpan.FromDays(value);
                return true;
            case 'h':
            case 'H':
                if (value > 3650 * 24)
                {
                    return false;
                }

                duration = TimeSpan.FromHours(value);
                return true;
            case 'm':
            case 'M':
                if (value > 3650 * 24 * 60)
                {
                    return false;
                }

                duration = TimeSpan.FromMinutes(value);
                return true;
            default:
                return false;
        }
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalDays >= 1 && duration.TotalDays % 1 == 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}d", (int)duration.TotalDays);
        }

        if (duration.TotalHours >= 1 && duration.TotalHours % 1 == 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}h", (int)duration.TotalHours);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0}m", Math.Max(1, (int)Math.Ceiling(duration.TotalMinutes)));
    }
}
