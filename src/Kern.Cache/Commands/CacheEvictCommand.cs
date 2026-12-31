using Kern.Core;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Cache.Commands;

/// <summary>
/// Evicts all multi-node output cache entries associated with a given tag (<c>cache:evict &lt;tag&gt;</c>).
/// </summary>
public sealed class CacheEvictCommand : IKernCommand
{
    public string Name => "cache:evict";

    public string Description => "Evict multi-node output cache entries by tag";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count != 1 || string.IsNullOrWhiteSpace(context.Arguments[0]))
        {
            context.Console.MarkupLine("[red]Usage: cache:evict <tag>[/]");
            return 1;
        }

        string tag = context.Arguments[0].Trim();
        if (tag.Length > 128)
        {
            context.Console.MarkupLine("[red]Cache tag cannot exceed 128 characters.[/]");
            return 1;
        }

        IOutputCacheStore? outputCacheStore = context.App.Services.GetService<IOutputCacheStore>();
        if (outputCacheStore is null)
        {
            context.Console.MarkupLine("[red]Output caching is not registered. Enable KernCachePackage with EnableOutputCache = true.[/]");
            return 1;
        }

        await outputCacheStore.EvictByTagAsync(tag, cancellationToken);
        context.Console.MarkupLine($"[green]Evicted output cache tag[/] [bold]{Markup.Escape(tag)}[/].");
        return 0;
    }
}
