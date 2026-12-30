using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Auth.Commands;

public sealed class AuthTokenRevokeCommand : IKernCommand
{
    public string Name => "auth:token-revoke";

    public string Description => "Revoke an API token by ID or all active API tokens for a user";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out Guid? tokenId, out string? userId, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernApiTokenManager tokenManager = context.App.Services.GetRequiredService<IKernApiTokenManager>();

        if (userId is not null)
        {
            int count = await tokenManager.RevokeAllForUserAsync(userId, cancellationToken);
            if (count == 0)
            {
                context.Console.MarkupLine(
                    $"[grey]{Markup.Escape($"No active API tokens found for user '{userId}'.")}[/]");
                return 0;
            }

            string noun = count == 1 ? "token" : "tokens";
            context.Console.MarkupLine(
                $"[green]{Markup.Escape($"Revoked {count} active API {noun} for user '{userId}'.")}[/]");
            return 0;
        }

        Guid targetId = tokenId!.Value;
        bool revoked = await tokenManager.RevokeTokenAsync(targetId, cancellationToken);
        if (!revoked)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"API token '{targetId.ToString("D", CultureInfo.InvariantCulture)}' was not found or is already revoked.")}[/]");
            return 1;
        }

        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Revoked API token '{targetId.ToString("D", CultureInfo.InvariantCulture)}'.")}[/]");
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out Guid? tokenId,
        out string? userId,
        out string? error)
    {
        tokenId = null;
        userId = null;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];

            if (TryReadOptionValue(args, ref i, "--user", out string? userValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (userId is not null)
                {
                    error = "Option '--user' may only be specified once.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(userValue))
                {
                    error = "Option '--user' requires a non-empty user ID.";
                    return false;
                }

                userId = userValue;
                continue;
            }

            if (arg.StartsWith('-', StringComparison.Ordinal))
            {
                error = $"Unknown option '{arg}'. Usage: auth:token-revoke <token-id> | --user <user-id>.";
                return false;
            }

            if (tokenId is not null)
            {
                error = $"Unexpected argument '{arg}'. Usage: auth:token-revoke <token-id> | --user <user-id>.";
                return false;
            }

            if (!Guid.TryParse(arg, CultureInfo.InvariantCulture, out Guid parsed) || parsed == Guid.Empty)
            {
                error = $"Invalid token ID '{arg}'. Expected a non-empty GUID.";
                return false;
            }

            tokenId = parsed;
        }

        if (tokenId is not null && userId is not null)
        {
            error = "Specify either <token-id> or '--user <user-id>', not both.";
            return false;
        }

        if (tokenId is null && userId is null)
        {
            error = "Missing target. Usage: auth:token-revoke <token-id> | --user <user-id>.";
            return false;
        }

        return true;
    }

    private static bool TryReadOptionValue(
        IReadOnlyList<string> args,
        ref int index,
        string optionName,
        out string? value,
        out string? error)
    {
        string arg = args[index];
        value = null;
        error = null;

        if (string.Equals(arg, optionName, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Count)
            {
                error = $"Missing value for '{optionName}'.";
                return true;
            }

            index++;
            value = args[index];
            return true;
        }

        string prefix = $"{optionName}=";
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = arg[prefix.Length..];
            return true;
        }

        return false;
    }
}
