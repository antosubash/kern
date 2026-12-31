using System.Globalization;
using Spectre.Console;

namespace Kern.Core.Features.Commands;

/// <summary>
/// Lists declared feature flags, rollout percentages, and targeting counts (never raw user identifiers, Rule 14).
/// </summary>
public sealed class FeatureListCommand : IKernCommand
{
    public string Name => "feature:list";

    public string Description => "List declared feature flags and their rollout state";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: feature:list.")}[/]");
            return 1;
        }

        if (!FeatureCommandHelpers.TryResolveServices(context, Name, out IFeatureFlagStore store, out KernFeatureFlagsOptions options, out _))
        {
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        IReadOnlyList<FeatureFlagDefinition> persisted = await store.ListAsync(cancellationToken);
        Dictionary<string, FeatureFlagDefinition> byName = persisted.ToDictionary(
            static flag => flag.Name,
            StringComparer.Ordinal);

        if (options.DeclaredFlags.Count == 0)
        {
            context.Console.MarkupLine(
                $"[grey]{Markup.Escape($"No feature flags declared ({store.DriverName}).")}[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title(Markup.Escape($"Feature Flags ({store.DriverName})"))
            .AddColumn(new TableColumn("Flag").NoWrap())
            .AddColumn(new TableColumn("State").NoWrap())
            .AddColumn(new TableColumn("Percentage").NoWrap())
            .AddColumn("Roles")
            .AddColumn(new TableColumn("Users").NoWrap())
            .AddColumn("Updated (UTC)")
            .AddColumn("Description");

        foreach ((string flagName, DeclaredFeatureFlag declared) in options.DeclaredFlags.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            bool hasPersisted = byName.TryGetValue(flagName, out FeatureFlagDefinition? stored);
            FeatureFlagDefinition effective = stored
                ?? FeatureFlagDefinition.FromDeclared(declared, DateTimeOffset.UnixEpoch);

            string stateMarkup = effective.Enabled ? "[green]enabled[/]" : "[grey]disabled[/]";
            string rolesDisplay = effective.AllowedRoles.Count > 0
                ? Markup.Escape(string.Join(", ", effective.AllowedRoles))
                : "-";
            // Never print raw user emails or IDs in CLI output (Rule 14).
            string usersDisplay = effective.AllowedUsers.Count > 0
                ? $"{effective.AllowedUsers.Count.ToString(CultureInfo.InvariantCulture)} targeted"
                : "-";
            string updatedDisplay = hasPersisted
                ? Markup.Escape(effective.UpdatedAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture))
                : "default";

            table.AddRow(
                Markup.Escape(flagName),
                stateMarkup,
                $"{effective.Percentage.ToString(CultureInfo.InvariantCulture)}%",
                rolesDisplay,
                usersDisplay,
                updatedDisplay,
                Markup.Escape(effective.Description ?? string.Empty));
        }

        context.Console.Write(table);
        return 0;
    }
}
