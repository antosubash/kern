using System.Globalization;
using Kern.Core;
using Kern.Jobs.Batches;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class QueueBatchCommand : IKernCommand
{
    private const int _defaultLimit = 25;

    public string Name => "queue:batch";

    public string Description => "Inspect durable job batches and chains without exposing payloads";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out Guid? batchId, out int limit, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernJobBatches batches = context.App.Services.GetRequiredService<IKernJobBatches>();

        if (batchId is { } id)
        {
            JobBatchProgress? progress = await batches.GetProgressAsync(id, cancellationToken);
            if (progress is null)
            {
                context.Console.MarkupLine($"[red]{Markup.Escape($"Batch '{id}' was not found.")}[/]");
                return 1;
            }

            Table single = new Table()
                .Border(TableBorder.Rounded)
                .AddColumn("Field")
                .AddColumn("Value");

            single.AddRow("ID", progress.BatchId.ToString());
            single.AddRow("Name", Markup.Escape(progress.Name));
            single.AddRow("Mode", progress.Mode.ToString());
            single.AddRow("Status", progress.Status.ToString());
            single.AddRow("Progress", $"{progress.ProgressPercent.ToString(CultureInfo.InvariantCulture)}%");
            single.AddRow("Completed", progress.CompletedJobs.ToString(CultureInfo.InvariantCulture));
            single.AddRow("Pending", progress.PendingJobs.ToString(CultureInfo.InvariantCulture));
            single.AddRow("Failed", progress.FailedJobs.ToString(CultureInfo.InvariantCulture));
            single.AddRow("Total", progress.TotalJobs.ToString(CultureInfo.InvariantCulture));
            single.AddRow("Created At", progress.CreatedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
            single.AddRow(
                "Finished At",
                progress.FinishedAt?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? "-");

            context.Console.Write(single);
            return 0;
        }

        IReadOnlyList<JobBatchSummary> list = await batches.ListAsync(limit, status: null, cancellationToken);
        if (list.Count == 0)
        {
            context.Console.MarkupLine("[grey]No job batches found.[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("ID")
            .AddColumn("Name")
            .AddColumn("Mode")
            .AddColumn("Status")
            .AddColumn("Done/Total")
            .AddColumn("Failed")
            .AddColumn("Created At");

        foreach (JobBatchSummary item in list)
        {
            table.AddRow(
                item.BatchId.ToString(),
                Markup.Escape(item.Name),
                item.Mode.ToString(),
                item.Status.ToString(),
                $"{item.CompletedJobs.ToString(CultureInfo.InvariantCulture)}/{item.TotalJobs.ToString(CultureInfo.InvariantCulture)}",
                item.FailedJobs.ToString(CultureInfo.InvariantCulture),
                item.CreatedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        }

        context.Console.Write(table);
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out Guid? batchId,
        out int limit,
        out string? error)
    {
        batchId = null;
        limit = _defaultLimit;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--limit", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Count)
                {
                    error = "Missing value for '--limit'.";
                    return false;
                }

                i++;
                if (!TryParseLimit(args[i], out limit, out error))
                {
                    return false;
                }

                continue;
            }

            if (arg.StartsWith("--limit=", StringComparison.Ordinal))
            {
                if (!TryParseLimit(arg["--limit=".Length..], out limit, out error))
                {
                    return false;
                }

                continue;
            }

            if (arg.StartsWith('-', StringComparison.Ordinal))
            {
                error = $"Unknown option '{arg}'. Usage: queue:batch [<id>] [--limit N].";
                return false;
            }

            if (batchId.HasValue)
            {
                error = $"Unexpected argument '{arg}'. Usage: queue:batch [<id>] [--limit N].";
                return false;
            }

            if (!Guid.TryParse(arg, out Guid parsed) || parsed == Guid.Empty)
            {
                error = $"Invalid batch ID '{arg}'. Expected a non-empty GUID.";
                return false;
            }

            batchId = parsed;
        }

        return true;
    }

    private static bool TryParseLimit(string value, out int limit, out string? error)
    {
        limit = _defaultLimit;
        error = null;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            || parsed <= 0
            || parsed > KernJobsValidator.MaxBatchItems)
        {
            error = $"Invalid value '{value}' for '--limit'. Expected an integer between 1 and {KernJobsValidator.MaxBatchItems}.";
            return false;
        }

        limit = parsed;
        return true;
    }
}
