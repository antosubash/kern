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
        }
        else
        {
            string noun = pruned == 1 ? "session" : "sessions";
            context.Console.MarkupLine($"[green]{Markup.Escape($"Pruned {pruned} expired or revoked auth {noun}.")}[/]");
        }

        IApiTokenStore? tokenStore = context.App.Services.GetService<IApiTokenStore>();
        if (tokenStore is not null)
        {
            await tokenStore.EnsureSchemaAsync(cancellationToken);
            int prunedTokens = await tokenStore.PruneExpiredAsync(cancellationToken);
            if (prunedTokens > 0)
            {
                string tokenNoun = prunedTokens == 1 ? "token" : "tokens";
                context.Console.MarkupLine(
                    $"[green]{Markup.Escape($"Pruned {prunedTokens} expired or revoked API {tokenNoun}.")}[/]");
            }
        }

        IAuthTokenStore? authTokenStore = context.App.Services.GetService<IAuthTokenStore>();
        if (authTokenStore is not null)
        {
            await authTokenStore.EnsureSchemaAsync(cancellationToken);
            int prunedAuthTokens = await authTokenStore.PruneExpiredAsync(cancellationToken);
            if (prunedAuthTokens > 0)
            {
                string authTokenNoun = prunedAuthTokens == 1 ? "token" : "tokens";
                context.Console.MarkupLine(
                    $"[green]{Markup.Escape($"Pruned {prunedAuthTokens} expired or consumed auth {authTokenNoun}.")}[/]");
            }
        }

        IPasskeyChallengeStore? challengeStore = context.App.Services.GetService<IPasskeyChallengeStore>();
        if (challengeStore is not null)
        {
            await challengeStore.EnsureSchemaAsync(cancellationToken);
            int prunedChallenges = await challengeStore.PruneExpiredAsync(cancellationToken);
            if (prunedChallenges > 0)
            {
                string challengeNoun = prunedChallenges == 1 ? "challenge" : "challenges";
                context.Console.MarkupLine(
                    $"[green]{Markup.Escape($"Pruned {prunedChallenges} expired or consumed passkey {challengeNoun}.")}[/]");
            }
        }

        return 0;
    }
}
