using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Settings.Commands;

internal static class SettingCommandHelpers
{
    public static bool TryResolveServices(
        KernCommandContext context,
        string commandName,
        out ISettingStore store,
        out KernSettingsService service,
        out KernSettingsOptions options)
    {
        ISettingStore? resolvedStore = context.App.Services.GetService<ISettingStore>();
        KernSettingsService? resolvedService = context.App.Services.GetService<KernSettingsService>();
        KernSettingsOptions? resolvedOptions = context.App.Services.GetService<KernSettingsOptions>();

        if (resolvedStore is null || resolvedService is null || resolvedOptions is null)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Command '{commandName}' requires Kern settings to be registered.")}[/]");
            store = null!;
            service = null!;
            options = null!;
            return false;
        }

        store = resolvedStore;
        service = resolvedService;
        options = resolvedOptions;
        return true;
    }

    public static string FormatDisplayValue(ISettingKey definition, SettingRecord? record)
    {
        if (definition.IsSecret)
        {
            return record is null ? "(unset)" : KernSettingsValidation.MaskedSecretValue;
        }

        return record is not null ? record.ValueJson : definition.SerializeDefaultJson();
    }
}
