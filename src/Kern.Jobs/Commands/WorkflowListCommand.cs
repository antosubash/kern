using System.Globalization;
using Kern.Core;
using Kern.Jobs.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class WorkflowListCommand : IKernCommand
{
    private const int _defaultLimit = 25;
    private const int _maxLimit = 500;

    public string Name => "workflow:list";

    public string Description => "List durable workflow runs";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out WorkflowStatus? status, out int limit, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernWorkflowEngine engine = context.App.Services.GetRequiredService<IKernWorkflowEngine>();
        IReadOnlyList<WorkflowRunSummary> runs = await engine.ListRunsAsync(status, limit, cancellationToken);

        if (runs.Count == 0)
        {
            context.Console.MarkupLine("[grey]No workflow runs found.[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Run ID")
            .AddColumn("Workflow")
            .AddColumn("Status")
            .AddColumn("Queue")
            .AddColumn("Version")
            .AddColumn("Updated");

        foreach (WorkflowRunSummary run in runs)
        {
            table.AddRow(
                Markup.Escape(run.RunId.ToString("D", CultureInfo.InvariantCulture)),
                Markup.Escape(run.WorkflowName),
                Markup.Escape(run.Status.ToString()),
                Markup.Escape(run.Queue),
                run.Version.ToString(CultureInfo.InvariantCulture),
                Markup.Escape(FormatTimestamp(run.UpdatedAt)));
        }

        context.Console.Write(table);
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out WorkflowStatus? status,
        out int limit,
        out string? error)
    {
        status = null;
        limit = _defaultLimit;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];

            if (TryReadOptionValue(args, ref i, "--status", out string? statusValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!TryParseStatus(statusValue!, out WorkflowStatus parsedStatus))
                {
                    error = $"Invalid status '{statusValue}'. Expected one of: {string.Join(", ", Enum.GetNames<WorkflowStatus>())}.";
                    return false;
                }

                status = parsedStatus;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--limit", out string? limitValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!int.TryParse(limitValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit) ||
                    parsedLimit < 1 ||
                    parsedLimit > _maxLimit)
                {
                    error = $"Invalid value '{limitValue}' for '--limit'. Expected an integer between 1 and {_maxLimit}.";
                    return false;
                }

                limit = parsedLimit;
                continue;
            }

            error = $"Unknown option or argument '{arg}'.";
            return false;
        }

        return true;
    }

    private static bool TryReadOptionValue(
        IReadOnlyList<string> args,
        ref int index,
        string optionName,
        out string? value,
        out string? error)
    {
        string arg = args[index];
        value = null;
        error = null;

        if (string.Equals(arg, optionName, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Count)
            {
                error = $"Missing value for '{optionName}'.";
                return true;
            }

            index++;
            value = args[index];
            return true;
        }

        string prefix = $"{optionName}=";
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = arg[prefix.Length..];
            return true;
        }

        return false;
    }

    private static bool TryParseStatus(string value, out WorkflowStatus status)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            status = default;
            return false;
        }

        return Enum.TryParse(value, ignoreCase: true, out status) && Enum.IsDefined(status);
    }

    private static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
