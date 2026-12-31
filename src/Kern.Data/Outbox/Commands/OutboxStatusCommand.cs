using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Data.Outbox.Commands;

public sealed class OutboxStatusCommand : IKernCommand
{
    public string Name => "outbox:status";

    public string Description => "Show pending, delayed, reserved, dispatched, and dead-lettered outbox message counts";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'.")}[/]");
            return 1;
        }

        IOutboxStore store = context.App.Services.GetRequiredService<IOutboxStore>();
        await store.EnsureSchemaAsync(cancellationToken);
        OutboxStats stats = await store.GetStatsAsync(cancellationToken);

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Driver")
            .AddColumn("Pending")
            .AddColumn("Delayed")
            .AddColumn("Reserved")
            .AddColumn("Dispatched")
            .AddColumn("Dead-Lettered");

        table.AddRow(
            Markup.Escape(store.DriverName),
            stats.Pending.ToString(CultureInfo.InvariantCulture),
            stats.Delayed.ToString(CultureInfo.InvariantCulture),
            stats.Reserved.ToString(CultureInfo.InvariantCulture),
            stats.Dispatched.ToString(CultureInfo.InvariantCulture),
            stats.DeadLettered.ToString(CultureInfo.InvariantCulture));

        context.Console.Write(table);
        return 0;
    }
}
