using Microsoft.Extensions.Configuration;

namespace Kern.Core;

/// <summary>
/// Selects which responsibilities a running Kern process executes.
/// Defaults to <see cref="All"/> for single-node monolith execution.
/// </summary>
public enum KernAppRole
{
    All = 0,
    Web = 1,
    Worker = 2,
}

/// <summary>
/// DI-registered descriptor exposing the resolved <see cref="KernAppRole"/> for the current host.
/// </summary>
public sealed record KernRuntimeRole(KernAppRole Role)
{
    public bool RunsWeb => Role.RunsWeb();

    public bool RunsWorkers => Role.RunsWorkers();
}

public static class KernAppRoleExtensions
{
    public static bool RunsWeb(this KernAppRole role) => role is KernAppRole.All or KernAppRole.Web;

    public static bool RunsWorkers(this KernAppRole role) => role is KernAppRole.All or KernAppRole.Worker;
}

/// <summary>
/// Parses and resolves <see cref="KernAppRole"/> from CLI flags (<c>--role</c>), configuration
/// (<c>KERN_ROLE</c>), and <see cref="KernOptions.Role"/>, rejecting unknown, blank, or duplicate values.
/// </summary>
public static class KernAppRoleResolver
{
    public const string CliFlagName = "--role";
    public const string ConfigurationKey = "KERN_ROLE";

    public static bool TryParse(string? rawValue, out KernAppRole role, out string? error)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            role = KernAppRole.All;
            error = "Role must not be empty or whitespace. Expected 'all', 'web', or 'worker'.";
            return false;
        }

        if (string.Equals(rawValue, "all", StringComparison.OrdinalIgnoreCase))
        {
            role = KernAppRole.All;
            error = null;
            return true;
        }

        if (string.Equals(rawValue, "web", StringComparison.OrdinalIgnoreCase))
        {
            role = KernAppRole.Web;
            error = null;
            return true;
        }

        if (string.Equals(rawValue, "worker", StringComparison.OrdinalIgnoreCase))
        {
            role = KernAppRole.Worker;
            error = null;
            return true;
        }

        role = KernAppRole.All;
        error = $"Invalid role '{rawValue}'. Expected 'all', 'web', or 'worker'.";
        return false;
    }

    public static void ExtractCliRole(
        string[] args,
        out KernAppRole? cliRole,
        out string[] remainingArgs,
        out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(args);

        cliRole = null;
        List<string> collectedErrors = [];

        if (args.Length == 0)
        {
            remainingArgs = [];
            errors = collectedErrors;
            return;
        }

        List<string>? filtered = null;
        bool seenRoleFlag = false;
        bool afterTerminator = false;

        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];

            if (afterTerminator)
            {
                filtered?.Add(arg);
                continue;
            }

            if (string.Equals(arg, "--", StringComparison.Ordinal))
            {
                afterTerminator = true;
                filtered?.Add(arg);
                continue;
            }

            if (string.Equals(arg, CliFlagName, StringComparison.Ordinal))
            {
                filtered ??= args[..index].ToList();

                if (seenRoleFlag)
                {
                    collectedErrors.Add("Duplicate '--role' option. Specify '--role' at most once.");
                    if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        index++;
                    }

                    continue;
                }

                seenRoleFlag = true;
                if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    collectedErrors.Add("Missing value for '--role'. Expected 'all', 'web', or 'worker'.");
                    continue;
                }

                string rawValue = args[++index];
                if (TryParse(rawValue, out KernAppRole parsed, out string? parseError))
                {
                    cliRole = parsed;
                }
                else
                {
                    collectedErrors.Add(parseError!);
                }

                continue;
            }

            if (arg.StartsWith(CliFlagName + "=", StringComparison.Ordinal))
            {
                filtered ??= args[..index].ToList();

                if (seenRoleFlag)
                {
                    collectedErrors.Add("Duplicate '--role' option. Specify '--role' at most once.");
                    continue;
                }

                seenRoleFlag = true;
                string inlineValue = arg[(CliFlagName.Length + 1)..];
                if (inlineValue.Length == 0)
                {
                    collectedErrors.Add("Missing value for '--role'. Expected 'all', 'web', or 'worker'.");
                    continue;
                }

                if (TryParse(inlineValue, out KernAppRole parsed, out string? parseError))
                {
                    cliRole = parsed;
                }
                else
                {
                    collectedErrors.Add(parseError!);
                }

                continue;
            }

            filtered?.Add(arg);
        }

        remainingArgs = filtered is null ? args : [.. filtered];
        errors = collectedErrors;
    }

    public static KernAppRole Resolve(
        KernAppRole? cliRole,
        IConfiguration configuration,
        KernAppRole configuredDefault,
        ICollection<string> errors,
        bool hasCliRoleError = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(errors);

        // Precedence: CLI --role > KERN_ROLE configuration/environment variable > KernOptions.Role.
        if (cliRole is { } explicitCliRole)
        {
            return explicitCliRole;
        }

        if (hasCliRoleError)
        {
            return configuredDefault;
        }

        string? configuredRaw = configuration[ConfigurationKey];
        if (configuredRaw is not null)
        {
            if (TryParse(configuredRaw, out KernAppRole envRole, out string? parseError))
            {
                return envRole;
            }

            errors.Add($"Invalid value for '{ConfigurationKey}': {parseError}");
            return configuredDefault;
        }

        return configuredDefault;
    }
}
