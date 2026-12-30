using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Cache.Commands;

public sealed class CachePruneCommand : IKernCommand
{
    public string Name => "cache:prune";

    public string Description => "Delete expired distributed cache entries";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: cache:prune.")}[/]");
            return 1;
        }

        IKernCacheStore? store = context.App.Services.GetService<IKernCacheStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern.Cache is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("cache:prune");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        int pruned = await store.PruneExpiredAsync(cancellationToken);

        if (pruned == 0)
        {
            context.Console.MarkupLine("[grey]No expired cache entries to prune.[/]");
            return 0;
        }

        string noun = pruned == 1 ? "entry" : "entries";
        string count = pruned.ToString(CultureInfo.InvariantCulture);
        context.Console.MarkupLine($"[green]{Markup.Escape($"Pruned {count} expired cache {noun}.")}[/]");
        return 0;
    }
}
