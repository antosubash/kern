using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Audit.Commands;

/// <summary>
/// Lists recent redacted audit events with optional action, outcome, and limit filters.
/// </summary>
public sealed class AuditListCommand : IKernCommand
{
    public string Name => "audit:list";

    public string Description => "List recent audit trail events";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out AuditQuery? query, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IAuditStore? store = context.App.Services.GetService<IAuditStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern audit trail is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("audit:list");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        IReadOnlyList<AuditEvent> events = await store.QueryAsync(query!, cancellationToken);

        if (events.Count == 0)
        {
            context.Console.MarkupLine(
                $"[grey]{Markup.Escape($"No matching audit events ({store.DriverName}).")}[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title(Markup.Escape($"Audit Events ({store.DriverName})"))
            .AddColumn(new TableColumn("ID").NoWrap())
            .AddColumn("Occurred (UTC)")
            .AddColumn("Action")
            .AddColumn("Outcome")
            .AddColumn("Actor")
            .AddColumn("Resource");

        foreach (AuditEvent entry in events)
        {
            string actorLabel = entry.ActorIdHash is null
                ? KernAuditRedactor.ToSnakeCase(entry.ActorType)
                : $"{KernAuditRedactor.ToSnakeCase(entry.ActorType)}:{KernAuditRedactor.ShortenHash(entry.ActorIdHash)}";

            string resourceLabel = FormatResource(entry);

            table.AddRow(
                Markup.Escape(entry.Id.ToString(CultureInfo.InvariantCulture)),
                Markup.Escape(entry.OccurredAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture)),
                Markup.Escape(entry.Action),
                Markup.Escape(KernAuditRedactor.ToLowerString(entry.Outcome)),
                Markup.Escape(actorLabel),
                Markup.Escape(resourceLabel));
        }

        context.Console.Write(table);
        return 0;
    }

    private static string FormatResource(AuditEvent entry)
    {
        if (entry.ResourceType is null)
        {
            return "-";
        }

        if (entry.ResourceKey is not null)
        {
            return $"{entry.ResourceType}:{entry.ResourceKey}";
        }

        if (entry.ResourceIdHash is not null)
        {
            return $"{entry.ResourceType}:{KernAuditRedactor.ShortenHash(entry.ResourceIdHash)}";
        }

        return entry.ResourceType;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out AuditQuery? query,
        out string? error)
    {
        query = null;
        error = null;

        string? action = null;
        AuditOutcome? outcome = null;
        int limit = KernAuditRedactor.DefaultQueryLimit;
        bool actionSpecified = false;
        bool outcomeSpecified = false;
        bool limitSpecified = false;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (TryReadOption(args, ref i, arg, "--action", out string? rawAction, out error))
            {
                if (actionSpecified)
                {
                    error = "Option '--action' may only be specified once.";
                    return false;
                }

                try
                {
                    action = KernAuditRedactor.ValidateAction(rawAction!);
                }
                catch (ArgumentException ex)
                {
                    error = ex.Message;
                    return false;
                }

                actionSpecified = true;
            }
            else if (error is not null)
            {
                return false;
            }
            else if (TryReadOption(args, ref i, arg, "--outcome", out string? rawOutcome, out error))
            {
                if (outcomeSpecified)
                {
                    error = "Option '--outcome' may only be specified once.";
                    return false;
                }

                if (!KernAuditRedactor.TryParseOutcome(rawOutcome, out AuditOutcome parsedOutcome))
                {
                    error = "Option '--outcome' must be one of: success, denied, failure.";
                    return false;
                }

                outcome = parsedOutcome;
                outcomeSpecified = true;
            }
            else if (error is not null)
            {
                return false;
            }
            else if (TryReadOption(args, ref i, arg, "--limit", out string? rawLimit, out error))
            {
                if (limitSpecified)
                {
                    error = "Option '--limit' may only be specified once.";
                    return false;
                }

                if (!int.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit) ||
                    parsedLimit is < 1 or > KernAuditRedactor.MaxQueryLimit)
                {
                    error = $"Option '--limit' must be an integer between 1 and {KernAuditRedactor.MaxQueryLimit}.";
                    return false;
                }

                limit = parsedLimit;
                limitSpecified = true;
            }
            else if (error is not null)
            {
                return false;
            }
            else
            {
                error = $"Unknown option or argument '{arg}'. Usage: audit:list [--action <action>] [--outcome <success|denied|failure>] [--limit <1-{KernAuditRedactor.MaxQueryLimit}>].";
                return false;
            }
        }

        query = new AuditQuery
        {
            Action = action,
            Outcome = outcome,
            Limit = limit,
        };
        return true;
    }

    private static bool TryReadOption(
        IReadOnlyList<string> args,
        ref int index,
        string arg,
        string optionName,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;

        if (string.Equals(arg, optionName, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Count)
            {
                error = $"Missing value for '{optionName}'.";
                return false;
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
