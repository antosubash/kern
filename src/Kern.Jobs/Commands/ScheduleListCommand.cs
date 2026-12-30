using System.Globalization;
using Kern.Core;
using Kern.Jobs.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class ScheduleListCommand : IKernCommand
{
    public string Name => "schedule:list";

    public string Description => "List recurring cron schedules with next and last run times";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: schedule:list.")}[/]");
            return 1;
        }

        IKernScheduler scheduler = context.App.Services.GetRequiredService<IKernScheduler>();
        IReadOnlyList<ScheduleState> schedules = await scheduler.ListAsync(cancellationToken);

        if (schedules.Count == 0)
        {
            context.Console.MarkupLine("[grey]No recurring schedules registered.[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Schedule")
            .AddColumn("Cron")
            .AddColumn("Time Zone")
            .AddColumn("Job")
            .AddColumn("Queue")
            .AddColumn("Last Run")
            .AddColumn("Next Run");

        foreach (ScheduleState schedule in schedules)
        {
            table.AddRow(
                Markup.Escape(schedule.Name),
                Markup.Escape(schedule.CronExpression),
                Markup.Escape(schedule.TimeZone),
                Markup.Escape(schedule.JobType),
                Markup.Escape(schedule.Queue),
                Markup.Escape(FormatTimestamp(schedule.LastRunAt)),
                Markup.Escape(FormatTimestamp(schedule.NextRunAt)));
        }

        context.Console.Write(table);
        return 0;
    }

    private static string FormatTimestamp(DateTimeOffset? timestamp) =>
        timestamp.HasValue
            ? timestamp.Value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)
            : "-";
}
