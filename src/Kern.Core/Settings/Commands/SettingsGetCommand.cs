using Spectre.Console;

namespace Kern.Core.Settings.Commands;

/// <summary>
/// Reads a declared setting value (masking secrets, Rule 14).
/// </summary>
public sealed class SettingsGetCommand : IKernCommand
{
    private const string _usage = "settings:get <key> [--user <userId>]";

    public string Name => "settings:get";

    public string Description => "Get the effective value of a declared setting";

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

        if (!SettingCommandHelpers.TryResolveServices(context, Name, out ISettingStore store, out _, out KernSettingsOptions options))
        {
            return 1;
        }

        if (!options.TryGetDeclared(keyName, out ISettingKey definition))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Setting '{keyName}' is not declared.")}[/]");
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);

        SettingRecord? record = null;
        if (userId is not null)
        {
            if (!definition.Scopes.HasFlag(SettingScopes.User))
            {
                context.Console.MarkupLine($"[red]{Markup.Escape($"Setting '{keyName}' does not support user scope.")}[/]");
                return 1;
            }

            if (!KernSettingsValidation.TryValidateScopeId(SettingScope.User, userId, out string? userError))
            {
                context.Console.MarkupLine($"[red]{Markup.Escape(userError!)}[/]");
                return 1;
            }

            record = await store.GetAsync(keyName, SettingScope.User, userId, cancellationToken);
        }

        record ??= await store.GetAsync(keyName, SettingScope.Global, string.Empty, cancellationToken);
        string display = SettingCommandHelpers.FormatDisplayValue(definition, record);
        context.Console.WriteLine(display);
        return 0;
    }
}
