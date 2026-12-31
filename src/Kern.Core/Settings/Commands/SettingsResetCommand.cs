using Spectre.Console;

namespace Kern.Core.Settings.Commands;

/// <summary>
/// Resets a declared setting back to its inherited default (never echoing raw user identifiers, Rule 14).
/// </summary>
public sealed class SettingsResetCommand : IKernCommand
{
    private const string _usage = "settings:reset <key> [--user <userId>]";

    public string Name => "settings:reset";

    public string Description => "Reset a declared setting override back to its default";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        string? keyName = null;
        string? userId = null;

        for (int i = 0; i < context.Arguments.Count; i++)
        {
            string arg = context.Arguments[i];
            if (string.Equals(arg, "--user", StringComparison.Ordinal))
            {
                if (userId is not null || i + 1 >= context.Arguments.Count)
                {
                    context.Console.MarkupLine($"[red]{Markup.Escape($"Invalid '--user' option. Usage: {_usage}")}[/]");
                    return 1;
                }

                userId = context.Arguments[++i];
                continue;
            }

            if (arg.Length > 0 && arg[0] == '-')
            {
                context.Console.MarkupLine($"[red]{Markup.Escape($"Unknown option '{arg}'. Usage: {_usage}")}[/]");
                return 1;
            }

            if (keyName is not null)
            {
                context.Console.MarkupLine($"[red]{Markup.Escape($"Unexpected argument '{arg}'. Usage: {_usage}")}[/]");
                return 1;
            }

            keyName = arg;
        }

        if (string.IsNullOrWhiteSpace(keyName))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Missing setting key. Usage: {_usage}")}[/]");
            return 1;
        }

        if (!SettingCommandHelpers.TryResolveServices(context, Name, out ISettingStore store, out KernSettingsService service, out KernSettingsOptions options))
        {
            return 1;
        }

        if (!options.TryGetDeclared(keyName, out ISettingKey definition))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Setting '{keyName}' is not declared.")}[/]");
            return 1;
        }

        SettingScope scope = userId is not null ? SettingScope.User : SettingScope.Global;
        string scopeId = userId ?? string.Empty;
        if (!KernSettingsValidation.TryValidateScopeId(scope, scopeId, out string? scopeError))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(scopeError!)}[/]");
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        bool deleted = await service.DeleteDeclaredFromWireAsync(definition, scope, scopeId, cancellationToken);
        string scopeLabel = scope == SettingScope.Global ? "global" : "user";
        string message = deleted
            ? $"Reset {scopeLabel} setting '{keyName}' to default."
            : $"No {scopeLabel} override existed for setting '{keyName}'.";
        context.Console.MarkupLine($"[green]{Markup.Escape(message)}[/]");
        return 0;
    }
}
