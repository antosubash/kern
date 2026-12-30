using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Auth.Commands;

public sealed class AuthRevokeCommand : IKernCommand
{
    public string Name => "auth:revoke";

    public string Description => "Revoke an authentication session or all active sessions for a user";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out Guid? sessionId, out string? userId, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernSessionManager sessionManager = context.App.Services.GetRequiredService<IKernSessionManager>();

        if (userId is not null)
        {
            int count = await sessionManager.RevokeAllForUserAsync(userId, cancellationToken);
            if (count == 0)
            {
                context.Console.MarkupLine(
                    $"[grey]{Markup.Escape($"No active sessions found for user '{userId}'.")}[/]");
                return 0;
            }

            string noun = count == 1 ? "session" : "sessions";
            context.Console.MarkupLine(
                $"[green]{Markup.Escape($"Revoked {count} active {noun} for user '{userId}'.")}[/]");
            return 0;
        }

        Guid targetId = sessionId!.Value;
        bool revoked = await sessionManager.RevokeSessionAsync(targetId, cancellationToken);
        if (!revoked)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Session '{targetId.ToString("D", CultureInfo.InvariantCulture)}' was not found or is already revoked.")}[/]");
            return 1;
        }

        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Revoked session '{targetId.ToString("D", CultureInfo.InvariantCulture)}'.")}[/]");
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out Guid? sessionId,
        out string? userId,
        out string? error)
    {
        sessionId = null;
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
                error = $"Unknown option '{arg}'. Usage: auth:revoke <session-id> | --user <user-id>.";
                return false;
            }

            if (sessionId is not null)
            {
                error = $"Unexpected argument '{arg}'. Usage: auth:revoke <session-id> | --user <user-id>.";
                return false;
            }

            if (!Guid.TryParse(arg, CultureInfo.InvariantCulture, out Guid parsed) || parsed == Guid.Empty)
            {
                error = $"Invalid session ID '{arg}'. Expected a non-empty GUID.";
                return false;
            }

            sessionId = parsed;
        }

        if (sessionId is not null && userId is not null)
        {
            error = "Specify either <session-id> or '--user <user-id>', not both.";
            return false;
        }

        if (sessionId is null && userId is null)
        {
            error = "Missing target. Usage: auth:revoke <session-id> | --user <user-id>.";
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
