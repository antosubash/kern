using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Locks.Commands;

/// <summary>
/// Lists active distributed locks with SHA-256 name hashes (never raw lock names, Rule 14).
/// </summary>
public sealed class LockListCommand : IKernCommand
{
    private const int _defaultLimit = 50;

    public string Name => "lock:list";

    public string Description => "List active distributed locks";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out int limit, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        ILockStore? store = context.App.Services.GetService<ILockStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern locks are not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("lock:list");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        IReadOnlyList<LockSummary> locks = await store.ListActiveAsync(limit, cancellationToken);

        if (locks.Count == 0)
        {
            context.Console.MarkupLine(
                $"[grey]{Markup.Escape($"No active distributed locks ({store.DriverName}).")}[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title(Markup.Escape($"Active Distributed Locks ({store.DriverName})"))
            .AddColumn(new TableColumn("Name Hash").NoWrap())
            .AddColumn("Owner")
            .AddColumn("Fencing Token")
            .AddColumn("Acquired (UTC)")
            .AddColumn("Expires (UTC)");

        foreach (LockSummary entry in locks)
        {
            string shortHash = entry.NameHash.Length > KernLockValidation.TelemetryHashPrefixLength
                ? entry.NameHash[..KernLockValidation.TelemetryHashPrefixLength]
                : entry.NameHash;

            table.AddRow(
                Markup.Escape(shortHash),
                Markup.Escape(entry.OwnerToken.ToString("D", CultureInfo.InvariantCulture)),
                Markup.Escape(entry.FencingToken.ToString(CultureInfo.InvariantCulture)),
                Markup.Escape(entry.AcquiredAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture)),
                Markup.Escape(entry.ExpiresAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture)));
        }

        context.Console.Write(table);
        return 0;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out int limit, out string? error)
    {
        limit = _defaultLimit;
        error = null;
        bool limitSpecified = false;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            string? rawValue;

            if (string.Equals(arg, "--limit", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Count)
                {
                    error = $"Missing value for '--limit'. Usage: lock:list [--limit <1-{KernLockValidation.MaxListLimit}>].";
                    return false;
                }

                i++;
                rawValue = args[i];
            }
            else if (arg.StartsWith("--limit=", StringComparison.Ordinal))
            {
                rawValue = arg["--limit=".Length..];
            }
            else
            {
                error = $"Unknown option or argument '{arg}'. Usage: lock:list [--limit <1-{KernLockValidation.MaxListLimit}>].";
                return false;
            }

            if (limitSpecified)
            {
                error = "Option '--limit' may only be specified once.";
                return false;
            }

            if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ||
                parsed is < 1 or > KernLockValidation.MaxListLimit)
            {
                error = $"Option '--limit' must be an integer between 1 and {KernLockValidation.MaxListLimit}.";
                return false;
            }

            limit = parsed;
            limitSpecified = true;
        }

        return true;
    }
}
