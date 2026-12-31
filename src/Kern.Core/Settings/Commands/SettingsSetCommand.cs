using System.Globalization;
using Spectre.Console;

namespace Kern.Core.Settings.Commands;

/// <summary>
/// Updates a declared setting value. Secret settings refuse positional CLI arguments and require
/// <c>--stdin</c> so secrets never leak into shell history or process arguments (Rule 14).
/// </summary>
public sealed class SettingsSetCommand : IKernCommand
{
    private const string _usage = "settings:set <key> (<value> | --stdin) [--user <userId>]";

    private readonly TextReader? _stdinOverride;

    public SettingsSetCommand(TextReader? stdinOverride = null)
    {
        _stdinOverride = stdinOverride;
    }

    public string Name => "settings:set";

    public string Description => "Set the value of a declared setting";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        string? keyName = null;
        string? rawValue = null;
        string? userId = null;
        bool readStdin = false;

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

            if (string.Equals(arg, "--stdin", StringComparison.Ordinal))
            {
                if (readStdin)
                {
                    context.Console.MarkupLine($"[red]{Markup.Escape($"Duplicate '--stdin' option. Usage: {_usage}")}[/]");
                    return 1;
                }

                readStdin = true;
                continue;
            }

            if (arg.Length > 0 && arg[0] == '-')
            {
                context.Console.MarkupLine($"[red]{Markup.Escape($"Unknown option '{arg}'. Usage: {_usage}")}[/]");
                return 1;
            }

            if (keyName is null)
            {
                keyName = arg;
            }
            else if (rawValue is null)
            {
                rawValue = arg;
            }
            else
            {
                context.Console.MarkupLine($"[red]{Markup.Escape($"Unexpected argument '{arg}'. Usage: {_usage}")}[/]");
                return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(keyName))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Missing setting key. Usage: {_usage}")}[/]");
            return 1;
        }

        if (readStdin && rawValue is not null)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Specify either a positional value or '--stdin', not both. Usage: {_usage}")}[/]");
            return 1;
        }

        if (!readStdin && rawValue is null)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape($"Missing setting value. Usage: {_usage}")}[/]");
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

        if (definition.IsSecret && !readStdin)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Secret setting '{keyName}' cannot be passed as a CLI argument. Pipe the value with '--stdin'.")}[/]");
            return 1;
        }

        if (readStdin)
        {
            TextReader reader = _stdinOverride ?? Console.In;
            rawValue = (await reader.ReadToEndAsync(cancellationToken)).TrimEnd('\r', '\n');
        }

        SettingScope scope = userId is not null ? SettingScope.User : SettingScope.Global;
        string scopeId = userId ?? string.Empty;
        if (!KernSettingsValidation.TryValidateScopeId(scope, scopeId, out string? scopeError))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(scopeError!)}[/]");
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        SettingWriteResult result = await service.SetDeclaredFromWireAsync(
            definition,
            scope,
            scopeId,
            rawValue!,
            expectedVersion: null,
            cancellationToken);

        if (!result.Succeeded)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(result.Error ?? "Failed to update setting.")}[/]");
            return 1;
        }

        string scopeLabel = scope == SettingScope.Global ? "global" : "user";
        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Saved {scopeLabel} setting '{keyName}' (version {result.Version.ToString(CultureInfo.InvariantCulture)}).")}[/]");
        return 0;
    }
}
