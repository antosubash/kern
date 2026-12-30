using System.Globalization;
using Kern.Core;
using Kern.Jobs.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class WorkflowStatusCommand : IKernCommand
{
    public string Name => "workflow:status";

    public string Description => "Inspect a durable workflow run, its recorded steps, and wait tokens";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseRunId(context.Arguments, out Guid runId, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernWorkflowEngine engine = context.App.Services.GetRequiredService<IKernWorkflowEngine>();
        WorkflowRunDetails? details = await engine.GetDetailsAsync(runId, cancellationToken);

        if (details is null)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Workflow run '{runId:D}' was not found.")}[/]");
            return 1;
        }

        RenderSummary(context.Console, details.Run);
        RenderSteps(context.Console, details.Steps);
        RenderTokens(context.Console, details.Tokens);
        return 0;
    }

    private static void RenderSummary(IAnsiConsole console, WorkflowRunSummary run)
    {
        Table summary = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Field")
            .AddColumn("Value");

        summary.AddRow("Run ID", Markup.Escape(run.RunId.ToString("D", CultureInfo.InvariantCulture)));
        summary.AddRow("Workflow", Markup.Escape(run.WorkflowName));
        summary.AddRow("Status", Markup.Escape(run.Status.ToString()));
        summary.AddRow("Queue", Markup.Escape(run.Queue));
        summary.AddRow("Version", run.Version.ToString(CultureInfo.InvariantCulture));
        summary.AddRow("Created", Markup.Escape(FormatTimestamp(run.CreatedAt)));
        summary.AddRow("Updated", Markup.Escape(FormatTimestamp(run.UpdatedAt)));

        if (run.WakeAt is { } wakeAt)
        {
            summary.AddRow("Wake At", Markup.Escape(FormatTimestamp(wakeAt)));
        }

        if (run.CompletedAt is { } completedAt)
        {
            summary.AddRow("Completed", Markup.Escape(FormatTimestamp(completedAt)));
        }

        if (run.FailureType is not null || run.FailureMessage is not null)
        {
            string failure = string.IsNullOrEmpty(run.FailureType)
                ? run.FailureMessage ?? string.Empty
                : $"{run.FailureType}: {run.FailureMessage}";
            summary.AddRow("Failure", Markup.Escape(failure));
        }

        console.Write(summary);
    }

    private static void RenderSteps(IAnsiConsole console, IReadOnlyList<WorkflowStepRecord> steps)
    {
        if (steps.Count == 0)
        {
            console.MarkupLine("[grey]No recorded steps.[/]");
            return;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Seq")
            .AddColumn("Kind")
            .AddColumn("Key")
            .AddColumn("Completed");

        foreach (WorkflowStepRecord step in steps)
        {
            table.AddRow(
                step.Sequence.ToString(CultureInfo.InvariantCulture),
                Markup.Escape(step.StepKind),
                Markup.Escape(step.StepKey),
                Markup.Escape(FormatTimestamp(step.CompletedAt)));
        }

        console.Write(table);
    }

    private static void RenderTokens(IAnsiConsole console, IReadOnlyList<WorkflowTokenRecord> tokens)
    {
        if (tokens.Count == 0)
        {
            console.MarkupLine("[grey]No wait tokens.[/]");
            return;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Token ID")
            .AddColumn("Step")
            .AddColumn("Status")
            .AddColumn("Expires")
            .AddColumn("Resolved");

        foreach (WorkflowTokenRecord token in tokens)
        {
            table.AddRow(
                Markup.Escape(token.TokenId),
                Markup.Escape(token.StepKey),
                Markup.Escape(token.Status),
                token.ExpiresAt is { } expiresAt ? Markup.Escape(FormatTimestamp(expiresAt)) : "-",
                token.ResolvedAt is { } resolvedAt ? Markup.Escape(FormatTimestamp(resolvedAt)) : "-");
        }

        console.Write(table);
    }

    private static bool TryParseRunId(IReadOnlyList<string> args, out Guid runId, out string? error)
    {
        runId = Guid.Empty;
        error = null;

        if (args.Count == 0)
        {
            error = "Missing argument. Usage: workflow:status <run-id>.";
            return false;
        }

        if (args.Count > 1)
        {
            error = $"Unexpected argument '{args[1]}'. Usage: workflow:status <run-id>.";
            return false;
        }

        string target = args[0];
        if (target.StartsWith('-', StringComparison.Ordinal))
        {
            error = $"Unknown option '{target}'. Usage: workflow:status <run-id>.";
            return false;
        }

        if (!Guid.TryParse(target, out Guid parsed) || parsed == Guid.Empty)
        {
            error = $"Invalid workflow run ID '{target}'. Expected a non-empty GUID.";
            return false;
        }

        runId = parsed;
        return true;
    }

    private static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
