using System.Globalization;
using Kern.Core;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class QueueWorkCommand : IKernCommand
{
    public string Name => "queue:work";

    public string Description => "Process background jobs from a queue";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(
                context.Arguments,
                out string? queue,
                out int? concurrency,
                out int? batchSize,
                out bool once,
                out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        KernJobsOptions options = context.App.Services.GetRequiredService<KernJobsOptions>();
        KernQueueWorker worker = context.App.Services.GetRequiredService<KernQueueWorker>();
        string targetQueue = queue ?? options.DefaultQueue;

        if (!KernJobsValidator.IsValidQueueName(targetQueue))
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Queue name '{targetQueue}' must match '^[a-z][a-z0-9:._-]*$'.")}[/]");
            return 1;
        }

        if (once)
        {
            int processed = await worker.ProcessOnceAsync(targetQueue, cancellationToken);
            string noun = processed == 1 ? "job" : "jobs";
            context.Console.MarkupLine(
                $"[green]{Markup.Escape($"Processed {processed.ToString(CultureInfo.InvariantCulture)} {noun} from '{targetQueue}'.")}[/]");
            return 0;
        }

        context.Console.MarkupLine(
            $"[grey]{Markup.Escape($"Worker listening on queue '{targetQueue}'...")}[/]");

        await worker.RunAsync(targetQueue, concurrency, batchSize, cancellationToken);
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out string? queue,
        out int? concurrency,
        out int? batchSize,
        out bool once,
        out string? error)
    {
        queue = null;
        concurrency = null;
        batchSize = null;
        once = false;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];

            if (string.Equals(arg, "--once", StringComparison.Ordinal))
            {
                once = true;
                continue;
            }

            if (arg.StartsWith("--once=", StringComparison.Ordinal))
            {
                error = "Flag '--once' does not accept a value.";
                return false;
            }

            if (TryReadFlagValue(args, ref i, "--queue", out string? queueValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!KernJobsValidator.IsValidQueueName(queueValue))
                {
                    error = $"Invalid queue name '{queueValue}'. Expected '^[a-z][a-z0-9:._-]*$'.";
                    return false;
                }

                queue = queueValue;
                continue;
            }

            if (TryReadFlagValue(args, ref i, "--concurrency", out string? concurrencyValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!int.TryParse(concurrencyValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
                {
                    error = $"Invalid value '{concurrencyValue}' for '--concurrency'. Expected a positive integer.";
                    return false;
                }

                concurrency = parsed;
                continue;
            }

            if (TryReadFlagValue(args, ref i, "--batch", out string? batchValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!int.TryParse(batchValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
                {
                    error = $"Invalid value '{batchValue}' for '--batch'. Expected a positive integer.";
                    return false;
                }

                batchSize = parsed;
                continue;
            }

            error = $"Unknown option or argument '{arg}'.";
            return false;
        }

        return true;
    }

    private static bool TryReadFlagValue(
        IReadOnlyList<string> args,
        ref int index,
        string flagName,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;

        string current = args[index];
        if (string.Equals(current, flagName, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Count)
            {
                error = $"Missing value for '{flagName}'.";
                return true;
            }

            index++;
            value = args[index];
            return true;
        }

        if (current.StartsWith(flagName + "=", StringComparison.Ordinal))
        {
            string inlineValue = current[(flagName.Length + 1)..];
            if (string.IsNullOrEmpty(inlineValue))
            {
                error = $"Missing value for '{flagName}'.";
                return true;
            }

            value = inlineValue;
            return true;
        }

        return false;
    }
}
