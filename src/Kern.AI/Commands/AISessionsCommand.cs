using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.AI.Commands;

public sealed class AISessionsCommand : IKernCommand
{
    private const int _defaultLimit = 25;
    private const int _maxLimit = 500;

    public string Name => "ai:sessions";

    public string Description => "List persisted AI agent sessions";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? agentName, out int limit, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IAgentSessionStore store = context.App.Services.GetRequiredService<IAgentSessionStore>();
        await store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<AgentSessionSummary> sessions = await store.ListAsync(agentName, limit, cancellationToken);
        if (sessions.Count == 0)
        {
            context.Console.MarkupLine("[grey]No AI sessions found.[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Session ID")
            .AddColumn("Agent")
            .AddColumn("Version")
            .AddColumn("Created")
            .AddColumn("Updated");

        foreach (AgentSessionSummary session in sessions)
        {
            table.AddRow(
                Markup.Escape(session.SessionId),
                Markup.Escape(session.AgentName),
                session.Version.ToString(CultureInfo.InvariantCulture),
                Markup.Escape(FormatTimestamp(session.CreatedAt)),
                Markup.Escape(FormatTimestamp(session.UpdatedAt)));
        }

        context.Console.Write(table);
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out string? agentName,
        out int limit,
        out string? error)
    {
        agentName = null;
        limit = _defaultLimit;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];

            if (TryReadOptionValue(args, ref i, "--agent", out string? agentValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!KernAIValidator.IsValidAgentName(agentValue))
                {
                    error = $"Invalid agent name '{agentValue}'. Expected '^[a-z][a-z0-9:._-]{{1,63}}$'.";
                    return false;
                }

                agentName = agentValue;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--limit", out string? limitValue, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!int.TryParse(limitValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit) ||
                    parsedLimit < 1 ||
                    parsedLimit > _maxLimit)
                {
                    error = $"Invalid value '{limitValue}' for '--limit'. Expected an integer between 1 and {_maxLimit}.";
                    return false;
                }

                limit = parsedLimit;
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
