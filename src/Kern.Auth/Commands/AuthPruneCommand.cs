using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Auth.Commands;

public sealed class AuthPruneCommand : IKernCommand
{
    public string Name => "auth:prune";

    public string Description => "Delete expired and revoked authentication sessions";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: auth:prune.")}[/]");
            return 1;
        }

        IAuthSessionStore store = context.App.Services.GetRequiredService<IAuthSessionStore>();
        await store.EnsureSchemaAsync(cancellationToken);

        int pruned = await store.PruneExpiredAsync(cancellationToken);
        if (pruned == 0)
        {
            context.Console.MarkupLine("[grey]No expired or revoked auth sessions to prune.[/]");
            return 0;
        }

        string noun = pruned == 1 ? "session" : "sessions";
        context.Console.MarkupLine($"[green]{Markup.Escape($"Pruned {pruned} expired or revoked auth {noun}.")}[/]");
        return 0;
    }
}
