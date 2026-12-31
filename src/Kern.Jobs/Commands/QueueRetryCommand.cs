using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class QueueRetryCommand : IKernCommand
{
    public string Name => "queue:retry";

    public string Description => "Retry a failed background job by ID or all failed jobs";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out long? failedJobId, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IQueueDriver driver = context.App.Services.GetRequiredService<IQueueDriver>();
        await driver.EnsureSchemaAsync(cancellationToken);

        int retried = await driver.RetryFailedAsync(failedJobId, cancellationToken);
        if (failedJobId is { } id && retried == 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Failed job {id.ToString(CultureInfo.InvariantCulture)} was not found.")}[/]");
            return 1;
        }

        string noun = retried == 1 ? "job" : "jobs";
        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Retried {retried.ToString(CultureInfo.InvariantCulture)} failed {noun}.")}[/]");
        return 0;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out long? failedJobId, out string? error)
    {
        failedJobId = null;
        error = null;

        if (args.Count == 0)
        {
            error = "Missing argument. Specify a failed job ID or '--all'.";
            return false;
        }

        if (args.Count > 1)
        {
            error = $"Unexpected argument '{args[1]}'. Usage: queue:retry <id|--all>.";
            return false;
        }

        string target = args[0];
        if (string.Equals(target, "--all", StringComparison.Ordinal)
            || string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (target.StartsWith('-', StringComparison.Ordinal))
        {
            error = $"Unknown option '{target}'. Usage: queue:retry <id|--all>.";
            return false;
        }

        if (long.TryParse(target, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) && parsed > 0)
        {
            failedJobId = parsed;
            return true;
        }

        error = $"Invalid failed job identifier '{target}'. Expected a positive integer ID or '--all'.";
        return false;
    }
}
