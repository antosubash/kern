using Kern.Core;
using Kern.Jobs.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Commands;

public sealed class WorkflowCancelCommand : IKernCommand
{
    public string Name => "workflow:cancel";

    public string Description => "Cancel a non-terminal durable workflow run";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseRunId(context.Arguments, out Guid runId, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernWorkflowEngine engine = context.App.Services.GetRequiredService<IKernWorkflowEngine>();
        bool cancelled = await engine.CancelAsync(runId, cancellationToken);

        if (!cancelled)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Workflow run '{runId:D}' was not found or is already in a terminal state.")}[/]");
            return 1;
        }

        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Cancelled workflow run '{runId:D}'.")}[/]");
        return 0;
    }

    private static bool TryParseRunId(IReadOnlyList<string> args, out Guid runId, out string? error)
    {
        runId = Guid.Empty;
        error = null;

        if (args.Count == 0)
        {
            error = "Missing argument. Usage: workflow:cancel <run-id>.";
            return false;
        }

        if (args.Count > 1)
        {
            error = $"Unexpected argument '{args[1]}'. Usage: workflow:cancel <run-id>.";
            return false;
        }

        string target = args[0];
        if (target.StartsWith('-', StringComparison.Ordinal))
        {
            error = $"Unknown option '{target}'. Usage: workflow:cancel <run-id>.";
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
}
