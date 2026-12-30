using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Storage.Commands;

public sealed class StorageCheckCommand : IKernCommand
{
    public string Name => "storage:check";

    public string Description => "Verify object storage backend connectivity and permissions";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: storage:check.")}[/]");
            return 1;
        }

        IKernStorage? storage = context.App.Services.GetService<IKernStorage>();
        if (storage is null)
        {
            Panel warning = new Panel("[yellow]Kern.Storage is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("storage:check");

            context.Console.Write(warning);
            return 1;
        }

        try
        {
            await storage.CheckHealthAsync(cancellationToken);

            Panel ok = new Panel(
                $"[green]Storage driver '{Markup.Escape(storage.DriverName)}' passed connectivity check.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Green)
                .Header("storage:check");

            context.Console.Write(ok);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // CLI health check must catch arbitrary provider failures and print a redacted error panel (Rule 14).
        catch (Exception)
#pragma warning restore CA1031
        {
            // Never print raw provider exception messages that could leak credentials or signed tokens (Rule 14).
            Panel failure = new Panel(
                $"[red]Storage driver '{Markup.Escape(storage.DriverName)}' failed connectivity check.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Red)
                .Header("storage:check");

            context.Console.Write(failure);
            return 1;
        }
    }
}
