using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Maintenance.Commands;

/// <summary>
/// Brings the application out of cluster-wide maintenance mode (<c>app:up</c>).
/// </summary>
public sealed class AppUpCommand : IKernCommand
{
    public string Name => "app:up";

    public string Description => "Bring the application out of cluster-wide maintenance mode";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine($"[red]Unexpected argument '{Markup.Escape(context.Arguments[0])}'. Command 'app:up' accepts no arguments.[/]");
            return 1;
        }

        IKernMaintenanceService? service = context.App.Services.GetService<IKernMaintenanceService>();
        if (service is null)
        {
            context.Console.MarkupLine("[red]Maintenance mode is not registered. Add KernMaintenancePackage in Bootstrap/AppOptions.cs.[/]");
            return 1;
        }

        await service.DisableAsync(cancellationToken);
        context.Console.MarkupLine($"[green]Application is now live[/] (driver: [bold]{Markup.Escape(service.DriverName)}[/]).");
        return 0;
    }
}
