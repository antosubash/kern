using System.Globalization;
using Kern.Core;
using Kern.Jobs.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class ScheduleRunCommand : IKernCommand
{
    public string Name => "schedule:run";

    public string Description => "Manually trigger a registered recurring schedule";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseScheduleName(context.Arguments, out string? scheduleName, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernScheduler scheduler = context.App.Services.GetRequiredService<IKernScheduler>();

        try
        {
            ScheduleTriggerResult result = await scheduler.TriggerAsync(scheduleName!, cancellationToken);
            string jobInfo = result.JobId.HasValue
                ? $" (job #{result.JobId.Value.ToString(CultureInfo.InvariantCulture)})"
                : string.Empty;

            context.Console.MarkupLine(
                $"[green]{Markup.Escape($"Triggered schedule '{result.Name}'{jobInfo}.")}[/]");
            return 0;
        }
        catch (KeyNotFoundException ex)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }
    }

    private static bool TryParseScheduleName(
        IReadOnlyList<string> args,
        out string? name,
        out string? error)
    {
        name = null;
        error = null;

        if (args.Count == 0)
        {
            error = "Missing argument. Usage: schedule:run <name>.";
            return false;
        }

        if (args.Count > 1)
        {
            error = $"Unexpected argument '{args[1]}'. Usage: schedule:run <name>.";
            return false;
        }

        string candidate = args[0];
        if (candidate.StartsWith('-', StringComparison.Ordinal))
        {
            error = $"Unknown option '{candidate}'. Usage: schedule:run <name>.";
            return false;
        }

        if (!KernJobsValidator.IsValidName(candidate))
        {
            error = $"Invalid schedule name '{candidate}'. Expected '^[a-z][a-z0-9:._-]*$'.";
            return false;
        }

        name = candidate;
        return true;
    }
}
