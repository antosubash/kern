using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.RateLimiting.Commands;

public sealed class RateLimitPruneCommand : IKernCommand
{
    public string Name => "ratelimit:prune";

    public string Description => "Delete expired distributed rate limit buckets";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: ratelimit:prune.")}[/]");
            return 1;
        }

        IRateLimitStore? store = context.App.Services.GetService<IRateLimitStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern.RateLimiting is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("ratelimit:prune");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        int pruned = await store.PruneExpiredAsync(cancellationToken);

        if (pruned == 0)
        {
            context.Console.MarkupLine("[grey]No expired rate limit buckets to prune.[/]");
            return 0;
        }

        string noun = pruned == 1 ? "bucket" : "buckets";
        string count = pruned.ToString(CultureInfo.InvariantCulture);
        context.Console.MarkupLine($"[green]{Markup.Escape($"Pruned {count} expired rate limit {noun}.")}[/]");
        return 0;
    }
}
