using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Kern.Core;

public static partial class KernStartupValidator
{
    internal static readonly FrozenSet<string> BuiltInCommandNames =
        new[] { "serve", "list", "route:list" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static void Validate(KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (string.IsNullOrWhiteSpace(options.AppName))
        {
            errors.Add("AppName must not be null, empty, or whitespace.");
        }

        if (options.HealthPath is not null)
        {
            ValidateRoutePath(options.HealthPath, "HealthPath", errors);
        }

        ValidateRoutePath(options.Routes.ApiPrefix, "Routes.ApiPrefix", errors);
        ValidateCommands(options.Commands, errors);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    private static void ValidateRoutePath(string? value, string settingName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{settingName} must not be null, empty, or whitespace.");
            return;
        }

        if (!value.StartsWith('/', StringComparison.Ordinal))
        {
            errors.Add($"{settingName} ('{value}') must start with '/'.");
        }

        if (value.Any(char.IsWhiteSpace))
        {
            errors.Add($"{settingName} ('{value}') must not contain whitespace.");
        }
    }

    private static void ValidateCommands(IList<IKernCommand> commands, List<string> errors)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        for (int index = 0; index < commands.Count; index++)
        {
            IKernCommand? command = commands[index];
            if (command is null)
            {
                errors.Add($"Commands[{index}] must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(command.Name))
            {
                errors.Add($"Commands[{index}].Name must not be null, empty, or whitespace.");
                continue;
            }

            if (!CommandNameRegex().IsMatch(command.Name))
            {
                errors.Add(
                    $"Command name '{command.Name}' is invalid. Expected lowercase letters, digits, ':', '_', or '-', starting with a letter.");
            }

            if (BuiltInCommandNames.Contains(command.Name))
            {
                errors.Add($"Command name '{command.Name}' collides with a built-in Kern command.");
            }

            if (!seen.Add(command.Name))
            {
                errors.Add($"Duplicate command name '{command.Name}'.");
            }
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9:_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex CommandNameRegex();
}
