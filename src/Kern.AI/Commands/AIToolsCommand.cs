using Kern.AI.Tools;
using Kern.Core;
using Spectre.Console;

namespace Kern.AI.Commands;

public sealed class AIToolsCommand : IKernCommand
{
    public string Name => "ai:tools";

    public string Description => "List built-in Kern AI framework tools";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'.")}[/]");
            return Task.FromResult(1);
        }

        IReadOnlyList<KernBuiltInToolDescriptor> tools = KernFrameworkTools.DescribeBuiltInTools();
        if (tools.Count == 0)
        {
            context.Console.MarkupLine("[grey]No built-in AI tools available.[/]");
            return Task.FromResult(0);
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn(new TableColumn("Name").NoWrap())
            .AddColumn(new TableColumn("Subsystem").NoWrap())
            .AddColumn(new TableColumn("Mutation").NoWrap())
            .AddColumn(new TableColumn("Approval").NoWrap())
            .AddColumn("Description");

        foreach (KernBuiltInToolDescriptor tool in tools)
        {
            table.AddRow(
                Markup.Escape(tool.Name),
                Markup.Escape(tool.Subsystem),
                tool.IsMutation ? "Yes" : "No",
                tool.RequiresApprovalByDefault ? "Required" : "None",
                Markup.Escape(tool.Description));
        }

        context.Console.Write(table);
        return Task.FromResult(0);
    }
}
