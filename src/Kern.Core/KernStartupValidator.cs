using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Kern.Core;

public static partial class KernStartupValidator
{
    internal static readonly FrozenSet<string> BuiltInCommandNames =
        new[] { "serve", "list", "route:list", "doctor" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static void Validate(KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        IConfiguration configuration = KernPackagePipeline.CreateFallbackConfiguration(options);
        ValidateAndRegister(options, configuration, environment: null);
    }

    internal static KernPackageRegistrationResult ValidateAndRegister(
        KernOptions options,
        IConfiguration configuration,
        IHostEnvironment? environment)
    {
        (KernPackageRegistrationResult registration, List<string> errors) =
            CollectValidationErrors(options, configuration, environment);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }

        return registration;
    }

    internal static (KernPackageRegistrationResult Registration, List<string> Errors) CollectValidationErrors(
        KernOptions options,
        IConfiguration configuration,
        IHostEnvironment? environment,
        KernAppRole? resolvedRole = null,
        IReadOnlyList<string>? preErrors = null)
    {
        List<string> errors = [];
        if (preErrors is { Count: > 0 })
        {
            errors.AddRange(preErrors);
        }

        if (!Enum.IsDefined(options.Role))
        {
            errors.Add($"Role value '{options.Role}' is invalid. Expected All, Web, or Worker.");
        }

        if (options.ShutdownTimeout is { } shutdownTimeout && shutdownTimeout < TimeSpan.Zero)
        {
            errors.Add("ShutdownTimeout must not be negative.");
        }

        KernAppRole effectiveRole = resolvedRole ?? (Enum.IsDefined(options.Role) ? options.Role : KernAppRole.All);

        if (string.IsNullOrWhiteSpace(options.AppName))
        {
            errors.Add("AppName must not be null, empty, or whitespace.");
        }

        if (options.HealthPath is not null)
        {
            ValidateRoutePath(options.HealthPath, "HealthPath", errors);
        }

        if (options.ReadinessPath is not null)
        {
            ValidateRoutePath(options.ReadinessPath, "ReadinessPath", errors);
        }

        if (!string.IsNullOrWhiteSpace(options.HealthPath)
            && !string.IsNullOrWhiteSpace(options.ReadinessPath)
            && string.Equals(options.HealthPath, options.ReadinessPath, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"ReadinessPath ('{options.ReadinessPath}') must differ from HealthPath ('{options.HealthPath}').");
        }

        ValidateRoutePath(options.Routes.ApiPrefix, "Routes.ApiPrefix", errors);
        ValidateCommands(options.Commands, errors);
        Authorization.KernAuthorizationStartupValidator.ValidateOptions(options.Authorization, errors);

        KernPackageRegistrationResult registration =
            KernPackagePipeline.Execute(options, configuration, environment, effectiveRole);
        errors.AddRange(registration.Errors);

        foreach (IKernCommand? command in options.Commands)
        {
            if (command is not null
                && !string.IsNullOrWhiteSpace(command.Name)
                && registration.Registrar.AppCommandNames.Contains(command.Name))
            {
                errors.Add(
                    $"Duplicate command name '{command.Name}' registered in both Options.Register and Options.Commands.");
            }
        }

        return (registration, errors);
    }

    internal static bool TryValidateCommandName(string? name, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Command name must not be null, empty, or whitespace.";
            return false;
        }

        if (!CommandNameRegex().IsMatch(name))
        {
            error =
                $"Command name '{name}' is invalid. Expected lowercase letters, digits, ':', '_', or '-', starting with a letter.";
            return false;
        }

        if (BuiltInCommandNames.Contains(name))
        {
            error = $"Command name '{name}' collides with a built-in Kern command.";
            return false;
        }

        error = null;
        return true;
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

            if (!TryValidateCommandName(command.Name, out string? nameError))
            {
                errors.Add(nameError!);
            }

            if (!seen.Add(command.Name))
            {
                errors.Add($"Duplicate command name '{command.Name}'.");
            }
        }
    }

    [GeneratedRegex(@"^[a-z][a-z0-9:_-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommandNameRegex();
}
