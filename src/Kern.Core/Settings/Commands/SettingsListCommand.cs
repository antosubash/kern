using System.Globalization;
using Spectre.Console;

namespace Kern.Core.Settings.Commands;

/// <summary>
/// Lists declared settings and their global override status (masking all secret values, Rule 14).
/// </summary>
public sealed class SettingsListCommand : IKernCommand
{
    public string Name => "settings:list";

    public string Description => "List declared application settings and global overrides";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: settings:list.")}[/]");
            return 1;
        }

        if (!SettingCommandHelpers.TryResolveServices(context, Name, out ISettingStore store, out _, out KernSettingsOptions options))
        {
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        IReadOnlyList<SettingRecord> globals = await store.ListAsync(SettingScope.Global, string.Empty, cancellationToken);
        Dictionary<string, SettingRecord> byKey = globals.ToDictionary(static r => r.Key, StringComparer.Ordinal);

        if (options.DeclaredSettings.Count == 0)
        {
            context.Console.MarkupLine(
                $"[grey]{Markup.Escape($"No settings declared ({store.DriverName}).")}[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title(Markup.Escape($"Settings ({store.DriverName})"))
            .AddColumn(new TableColumn("Key").NoWrap())
            .AddColumn(new TableColumn("Scope").NoWrap())
            .AddColumn(new TableColumn("Visibility").NoWrap())
            .AddColumn("Value")
            .AddColumn(new TableColumn("Version").NoWrap())
            .AddColumn("Description");

        foreach ((string keyName, ISettingKey definition) in options.DeclaredSettings.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            byKey.TryGetValue(keyName, out SettingRecord? record);
            string scopeLabel = definition.Scopes == SettingScopes.Global ? "global" : "user+global";
            string visibility = definition.IsSecret
                ? "[yellow]secret[/]"
                : definition.IsPublic ? "[green]public[/]" : "[grey]private[/]";
            string displayValue = SettingCommandHelpers.FormatDisplayValue(definition, record);
            string version = record is not null ? record.Version.ToString(CultureInfo.InvariantCulture) : "default";

            table.AddRow(
                Markup.Escape(keyName),
                scopeLabel,
                visibility,
                Markup.Escape(displayValue),
                version,
                Markup.Escape(definition.Description ?? string.Empty));
        }

        context.Console.Write(table);
        return 0;
    }
}
