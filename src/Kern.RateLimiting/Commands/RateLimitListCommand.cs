using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.RateLimiting.Commands;

public sealed class RateLimitListCommand : IKernCommand
{
    private const int _defaultLimit = 50;
    private const int _maxLimit = 1000;

    public string Name => "ratelimit:list";

    public string Description => "List active distributed rate limit buckets";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out int limit, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IRateLimitStore? store = context.App.Services.GetService<IRateLimitStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern.RateLimiting is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("ratelimit:list");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        IReadOnlyList<RateLimitBucketSummary> buckets = await store.ListActiveAsync(limit, cancellationToken);

        if (buckets.Count == 0)
        {
            context.Console.MarkupLine(
                $"[grey]{Markup.Escape($"No active rate limit buckets ({store.DriverName}).")}[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title(Markup.Escape($"Active Rate Limit Buckets ({store.DriverName})"))
            .AddColumn("Partition Key")
            .AddColumn("Hits")
            .AddColumn("Window Start (UTC)")
            .AddColumn("Window End (UTC)");

        foreach (RateLimitBucketSummary bucket in buckets)
        {
            table.AddRow(
                Markup.Escape(bucket.PartitionKey),
                Markup.Escape(bucket.HitCount.ToString(CultureInfo.InvariantCulture)),
                Markup.Escape(bucket.WindowStart.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture)),
                Markup.Escape(bucket.WindowEnd.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture)));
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
            string? rawValue = null;

            if (string.Equals(arg, "--limit", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Count)
                {
                    error = "Missing value for '--limit'. Usage: ratelimit:list [--limit <1-1000>].";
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
                error = $"Unknown option or argument '{arg}'. Usage: ratelimit:list [--limit <1-1000>].";
                return false;
            }

            if (limitSpecified)
            {
                error = "Option '--limit' may only be specified once.";
                return false;
            }

            if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ||
                parsed is < 1 or > _maxLimit)
            {
                error = $"Option '--limit' must be an integer between 1 and {_maxLimit}.";
                return false;
            }

            limit = parsed;
            limitSpecified = true;
        }

        return true;
    }
}
