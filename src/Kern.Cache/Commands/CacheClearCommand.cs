using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Cache.Commands;

public sealed class CacheClearCommand : IKernCommand
{
    public string Name => "cache:clear";

    public string Description => "Clear distributed cache entries";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out bool force, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernCacheStore? store = context.App.Services.GetService<IKernCacheStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern.Cache is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("cache:clear");

            context.Console.Write(warning);
            return 1;
        }

        if (!force)
        {
            Panel confirmation = new Panel("[yellow]Pass --force to clear all cache entries in this store scope.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("cache:clear");

            context.Console.Write(confirmation);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        int cleared = await store.ClearAsync(cancellationToken);

        if (cleared == 0)
        {
            context.Console.MarkupLine("[grey]No cache entries to clear.[/]");
            return 0;
        }

        string noun = cleared == 1 ? "entry" : "entries";
        string count = cleared.ToString(CultureInfo.InvariantCulture);
        context.Console.MarkupLine($"[green]{Markup.Escape($"Cleared {count} cache {noun}.")}[/]");
        return 0;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out bool force, out string? error)
    {
        force = false;
        error = null;

        foreach (string arg in args)
        {
            if (string.Equals(arg, "--force", StringComparison.Ordinal))
            {
                if (force)
                {
                    error = "Option '--force' may only be specified once.";
                    return false;
                }

                force = true;
                continue;
            }

            error = $"Unknown option or argument '{arg}'. Usage: cache:clear [--force].";
            return false;
        }

        return true;
    }
}
