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
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'.")}[/]");
            return 1;
        }

        await using AsyncServiceScope scope = context.App.Services.CreateAsyncScope();
        TContext db = scope.ServiceProvider.GetRequiredService<TContext>();

        string[] allMigrations = [.. db.Database.GetMigrations()];
        string[] applied = [.. await db.Database.GetAppliedMigrationsAsync(cancellationToken)];
        HashSet<string> appliedSet = new(applied, StringComparer.Ordinal);
        string[] pending = [.. allMigrations.Where(migration => !appliedSet.Contains(migration))];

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
