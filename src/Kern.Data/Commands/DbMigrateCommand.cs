using Kern.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Data.Commands;

public sealed class DbMigrateCommand<TContext> : IKernCommand
    where TContext : DbContext
{
    public string Name => "db:migrate";

    public string Description => "Apply pending EF Core PostgreSQL migrations";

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

        string[] pending = [.. await db.Database.GetPendingMigrationsAsync(cancellationToken)];
        if (pending.Length == 0)
        {
            Panel panel = new Panel(new Markup("[green]Database is up to date.[/]"))
            {
                Border = BoxBorder.Rounded,
                BorderStyle = new Style(Color.Green),
                Padding = new Padding(1, 0, 1, 0)
            };

            context.Console.Write(panel);
            return 0;
        }

        await db.Database.MigrateAsync(cancellationToken);

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Applied Migration");

        foreach (string migration in pending)
        {
            table.AddRow(Markup.Escape(migration));
        }

        context.Console.Write(table);
        return 0;
    }
}
