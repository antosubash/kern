using Kern.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Data.Commands;

public sealed class DbStatusCommand<TContext> : IKernCommand
    where TContext : DbContext
{
    public string Name => "db:status";

    public string Description => "Show applied and pending EF Core PostgreSQL migrations";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        await using AsyncServiceScope scope = context.App.Services.CreateAsyncScope();
        TContext db = scope.ServiceProvider.GetRequiredService<TContext>();

        string[] applied = [.. await db.Database.GetAppliedMigrationsAsync(cancellationToken)];
        string[] pending = [.. await db.Database.GetPendingMigrationsAsync(cancellationToken)];

        if (applied.Length == 0 && pending.Length == 0)
        {
            context.Console.MarkupLine("[grey]No migrations found.[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Migration")
            .AddColumn("Status");

        foreach (string migration in applied)
        {
            table.AddRow(Markup.Escape(migration), "[green]Applied[/]");
        }

        foreach (string migration in pending)
        {
            table.AddRow(Markup.Escape(migration), "[yellow]Pending[/]");
        }

        context.Console.Write(table);
        return 0;
    }
}
