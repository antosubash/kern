using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Idempotency.Commands;

/// <summary>
/// Deletes expired HTTP idempotency records from the configured <see cref="IIdempotencyStore"/>.
/// Rejects unknown arguments and options strictly (Rule 11).
/// </summary>
public sealed class IdempotencyPruneCommand : IKernCommand
{
    public string Name => "idempotency:prune";

    public string Description => "Delete expired HTTP idempotency key records";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: idempotency:prune.")}[/]");
            return 1;
        }

        IIdempotencyStore? store = context.App.Services.GetService<IIdempotencyStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern idempotency is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("idempotency:prune");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        int pruned = await store.PruneExpiredAsync(cancellationToken);
        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Pruned {pruned} expired idempotency record(s) ({store.DriverName}).")}[/]");
        return 0;
    }
}
