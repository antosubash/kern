using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class QueueStatusCommand : IKernCommand
{
    public string Name => "queue:status";

    public string Description => "Show pending, delayed, reserved, and failed job counts for a queue";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? queue, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        KernJobsOptions options = context.App.Services.GetRequiredService<KernJobsOptions>();
        IQueueDriver driver = context.App.Services.GetRequiredService<IQueueDriver>();
        string targetQueue = queue ?? options.DefaultQueue;

        if (!KernJobsValidator.IsValidQueueName(targetQueue))
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Queue name '{targetQueue}' must match '^[a-z][a-z0-9:._-]*$'.")}[/]");
            return 1;
        }

        await driver.EnsureSchemaAsync(cancellationToken);
        QueueSizes sizes = await driver.GetSizesAsync(targetQueue, cancellationToken);

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Queue")
            .AddColumn("Pending")
            .AddColumn("Delayed")
            .AddColumn("Reserved")
            .AddColumn("Failed");

        table.AddRow(
            Markup.Escape(sizes.Queue),
            sizes.Pending.ToString(CultureInfo.InvariantCulture),
            sizes.Delayed.ToString(CultureInfo.InvariantCulture),
            sizes.Reserved.ToString(CultureInfo.InvariantCulture),
            sizes.Failed.ToString(CultureInfo.InvariantCulture));

        context.Console.Write(table);
        return 0;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out string? queue, out string? error)
    {
        queue = null;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];

            if (string.Equals(arg, "--queue", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Count)
                {
                    error = "Missing value for '--queue'.";
                    return false;
                }

                i++;
                string value = args[i];
                if (!KernJobsValidator.IsValidQueueName(value))
                {
                    error = $"Invalid queue name '{value}'. Expected '^[a-z][a-z0-9:._-]*$'.";
                    return false;
                }

                queue = value;
                continue;
            }

            if (arg.StartsWith("--queue=", StringComparison.Ordinal))
            {
                string value = arg["--queue=".Length..];
                if (!KernJobsValidator.IsValidQueueName(value))
                {
                    error = $"Invalid queue name '{value}'. Expected '^[a-z][a-z0-9:._-]*$'.";
                    return false;
                }

                queue = value;
                continue;
            }

            error = $"Unknown option or argument '{arg}'.";
            return false;
        }

        return true;
    }
}
