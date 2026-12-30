using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class QueueFailedCommand : IKernCommand
{
    private const int _defaultLimit = 25;

    public string Name => "queue:failed";

    public string Description => "List permanently failed background jobs";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out int limit, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IQueueDriver driver = context.App.Services.GetRequiredService<IQueueDriver>();
        await driver.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<FailedJobRecord> failed = await driver.GetFailedAsync(limit, cancellationToken);
        if (failed.Count == 0)
        {
            context.Console.MarkupLine("[grey]No failed jobs found.[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("ID")
            .AddColumn("Queue")
            .AddColumn("Job")
            .AddColumn("Attempts")
            .AddColumn("Error")
            .AddColumn("Failed At");

        foreach (FailedJobRecord record in failed)
        {
            string formattedError = $"{record.ExceptionType}: {KernJobRedactor.RedactMessage(record.ExceptionMessage)}";
            table.AddRow(
                record.Id.ToString(CultureInfo.InvariantCulture),
                Markup.Escape(record.Queue),
                Markup.Escape(record.JobType),
                record.Attempts.ToString(CultureInfo.InvariantCulture),
                Markup.Escape(formattedError),
                Markup.Escape(record.FailedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)));
        }

        context.Console.Write(table);
        return 0;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out int limit, out string? error)
    {
        limit = _defaultLimit;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            string? value;

            if (string.Equals(arg, "--limit", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Count)
                {
                    error = "Missing value for '--limit'.";
                    return false;
                }

                i++;
                value = args[i];
            }
            else if (arg.StartsWith("--limit=", StringComparison.Ordinal))
            {
                value = arg["--limit=".Length..];
            }
            else
            {
                error = $"Unknown option or argument '{arg}'.";
                return false;
            }

            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
            {
                error = $"Invalid value '{value}' for '--limit'. Expected a positive integer.";
                return false;
            }

            limit = parsed;
        }

        return true;
    }
}
