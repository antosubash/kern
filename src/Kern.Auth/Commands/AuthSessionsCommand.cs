using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Auth.Commands;

public sealed class AuthSessionsCommand : IKernCommand
{
    private const int _defaultLimit = 50;
    private const int _maxLimit = 500;

    public string Name => "auth:sessions";

    public string Description => "List active authentication sessions";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? userId, out int limit, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IAuthSessionStore store = context.App.Services.GetRequiredService<IAuthSessionStore>();
        await store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<AuthSessionSummary> sessions = await store.ListActiveAsync(userId, limit, cancellationToken);
        if (sessions.Count == 0)
        {
            context.Console.MarkupLine("[grey]No active auth sessions found.[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Session ID")
            .AddColumn("User ID")
            .AddColumn("Created")
            .AddColumn("Last Seen")
            .AddColumn("Expires");

        foreach (AuthSessionSummary session in sessions)
        {
            table.AddRow(
                Markup.Escape(session.SessionId.ToString("D", CultureInfo.InvariantCulture)),
                Markup.Escape(session.UserId),
                Markup.Escape(FormatTimestamp(session.CreatedAt)),
                Markup.Escape(FormatTimestamp(session.LastSeenAt)),
                Markup.Escape(FormatTimestamp(session.ExpiresAt)));
        }

        context.Console.Write(table);
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out string? userId,
        out int limit,
        out string? error)
    {
        userId = null;
        limit = _defaultLimit;
        error = null;
        bool hasLimit = false;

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

            if (TryReadOptionValue(args, ref i, "--limit", out string? limitValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (hasLimit)
                {
                    error = "Option '--limit' may only be specified once.";
                    return false;
                }

                if (!int.TryParse(limitValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit)
                    || parsedLimit < 1
                    || parsedLimit > _maxLimit)
                {
                    error = $"Invalid value '{limitValue}' for '--limit'. Expected an integer between 1 and {_maxLimit}.";
                    return false;
                }

                limit = parsedLimit;
                hasLimit = true;
                continue;
            }

            error = $"Unknown option or argument '{arg}'.";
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

    private static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
