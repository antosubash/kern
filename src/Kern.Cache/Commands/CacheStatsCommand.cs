using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Cache.Commands;

public sealed class CacheStatsCommand : IKernCommand
{
    public string Name => "cache:stats";

    public string Description => "Display distributed cache driver and active entry statistics";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: cache:stats.")}[/]");
            return 1;
        }

        IKernCacheStore? store = context.App.Services.GetService<IKernCacheStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern.Cache is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("cache:stats");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        long activeEntries = await store.CountActiveAsync(cancellationToken);
        KernCacheOptions? options = context.App.Services.GetService<KernCacheOptions>();

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Setting")
            .AddColumn("Value");

        table.AddRow("Driver", Markup.Escape(store.DriverName));
        table.AddRow("Active Entries", Markup.Escape(activeEntries.ToString(CultureInfo.InvariantCulture)));

        if (options is not null)
        {
            table.AddRow("Key Prefix", Markup.Escape(string.IsNullOrEmpty(options.KeyPrefix) ? "(none)" : options.KeyPrefix));
            table.AddRow("Default Expiration", Markup.Escape(options.DefaultExpiration.ToString("c", CultureInfo.InvariantCulture)));
            table.AddRow("Local Cache Expiration", Markup.Escape(options.DefaultLocalCacheExpiration.ToString("c", CultureInfo.InvariantCulture)));
            table.AddRow("Max Payload Bytes", Markup.Escape(options.MaximumPayloadBytes.ToString(CultureInfo.InvariantCulture)));
            table.AddRow("Max Key Length", Markup.Escape(options.MaximumKeyLength.ToString(CultureInfo.InvariantCulture)));
        }

        context.Console.Write(table);
        return 0;
    }
}
