using Microsoft.AspNetCore.Routing;
using Spectre.Console;

namespace Kern.Core.Commands;

public sealed class RouteListCommand : IKernCommand
{
    public string Name => "route:list";

    public string Description => "List registered HTTP routes";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        IReadOnlyList<KernRouteDescriptor> routes =
            KernRouteInspector.GetRoutes(((IEndpointRouteBuilder)context.App).DataSources);

        if (routes.Count == 0)
        {
            context.Console.MarkupLine("[grey]No routes registered.[/]");
            return Task.FromResult(0);
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Method")
            .AddColumn("Pattern")
            .AddColumn("Name");

        foreach (KernRouteDescriptor route in routes)
        {
            string methods = string.Join(" ", route.Methods.Select(FormatMethodBadge));
            table.AddRow(
                methods,
                Markup.Escape(route.Pattern),
                Markup.Escape(route.Name ?? string.Empty));
        }

        context.Console.Write(table);
        return Task.FromResult(0);
    }

    private static string FormatMethodBadge(string method)
    {
        string upper = method.ToUpperInvariant();
        string escaped = Markup.Escape(upper);

        return upper switch
        {
            "GET" => $"[green]{escaped}[/]",
            "POST" => $"[blue]{escaped}[/]",
            "PUT" or "PATCH" => $"[yellow]{escaped}[/]",
            "DELETE" => $"[red]{escaped}[/]",
            _ => $"[grey]{escaped}[/]"
        };
    }
}
