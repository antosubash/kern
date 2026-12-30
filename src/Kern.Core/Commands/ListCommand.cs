using Spectre.Console;

namespace Kern.Core.Commands;

public sealed class ListCommand : IKernCommand
{
    public string Name => "list";

    public string Description => "List available commands";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Command")
            .AddColumn("Description");

        foreach (IKernCommand command in context.Commands.OrderBy(static c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            table.AddRow(
                $"[green]{Markup.Escape(command.Name)}[/]",
                Markup.Escape(command.Description));
        }

        context.Console.Write(table);
        return Task.FromResult(0);
    }
}
