using System.Globalization;
using Spectre.Console;

namespace Kern.Core.Features.Commands;

/// <summary>
/// Enables a declared feature flag with optional rollout percentage, role, and user targeting.
/// Rejects unknown flags, invalid percentages, and unknown CLI options (Rule 11).
/// Never echoes raw user identifiers in output (Rule 14).
/// </summary>
public sealed class FeatureEnableCommand : IKernCommand
{
    public string Name => "feature:enable";

    public string Description => "Enable a declared feature flag";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out EnableArgs parsed, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        if (!FeatureCommandHelpers.TryResolveServices(context, Name, out IFeatureFlagStore store, out KernFeatureFlagsOptions options, out KernFeatureDefinitionProvider? provider))
        {
            return 1;
        }

        if (!FeatureCommandHelpers.TryValidateDeclaredFlag(parsed.FlagName, options, out error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        FeatureFlagDefinition? existing = await store.GetAsync(parsed.FlagName, cancellationToken);
        DeclaredFeatureFlag declared = options.DeclaredFlags[parsed.FlagName];

        bool hasTargetingArgs = parsed.Roles.Count > 0 || parsed.Users.Count > 0;
        int nextPercentage = parsed.Percentage
            ?? (existing is { Enabled: true }
                ? existing.Percentage
                : hasTargetingArgs ? 0 : 100);

        List<string> roles = existing is null ? [] : [.. existing.AllowedRoles];
        roles.AddRange(parsed.Roles);

        List<string> users = existing is null ? [] : [.. existing.AllowedUsers];
        users.AddRange(parsed.Users);

        FeatureFlagDefinition updated = new FeatureFlagDefinition(
            parsed.FlagName,
            Enabled: true,
            nextPercentage,
            users,
            roles,
            existing?.Description ?? declared.Description,
            context.TimeProvider.GetUtcNow()).Normalize();

        await store.SetAsync(updated, cancellationToken);
        if (provider is not null)
        {
            await provider.InvalidateAsync(parsed.FlagName, cancellationToken);
        }

        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Enabled feature flag '{parsed.FlagName}' ({updated.Percentage}% rollout, {updated.AllowedRoles.Count} role(s), {updated.AllowedUsers.Count} user rule(s)).")}[/]");
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out EnableArgs parsed,
        out string? error)
    {
        string? flagName = null;
        int? percentage = null;
        List<string> roles = [];
        List<string> users = [];
        parsed = default;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];

            if (TryReadOptionValue(args, ref i, "--percentage", out string? rawPercentage, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (percentage.HasValue)
                {
                    error = "Option '--percentage' may only be specified once.";
                    return false;
                }

                if (!int.TryParse(rawPercentage, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ||
                    !KernFeatureFlagValidation.TryValidatePercentage(value, out error))
                {
                    error ??= "Option '--percentage' must be an integer between 0 and 100.";
                    return false;
                }

                percentage = value;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--role", out string? rawRole, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!KernFeatureFlagValidation.TryValidateTargetEntry(rawRole, "role", out error))
                {
                    return false;
                }

                roles.Add(rawRole!);
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--user", out string? rawUser, out error))
            {
                if (error is not null)
                {
                    return false;
                }

                if (!KernFeatureFlagValidation.TryValidateTargetEntry(rawUser, "user", out error))
                {
                    return false;
                }

                users.Add(rawUser!);
                continue;
            }

            if (arg.StartsWith('-', StringComparison.Ordinal))
            {
                error = $"Unknown option '{arg}'. Usage: feature:enable <flag> [--percentage N] [--role R] [--user U].";
                return false;
            }

            if (flagName is not null)
            {
                error = "Too many arguments. Usage: feature:enable <flag> [--percentage N] [--role R] [--user U].";
                return false;
            }

            flagName = arg;
        }

        if (flagName is null)
        {
            error = "Missing feature flag name. Usage: feature:enable <flag> [--percentage N] [--role R] [--user U].";
            return false;
        }

        if (!KernFeatureFlagValidation.TryValidateName(flagName, out error))
        {
            return false;
        }

        if (roles.Count > KernFeatureFlagsConstants.MaxTargetEntries || users.Count > KernFeatureFlagsConstants.MaxTargetEntries)
        {
            error = $"Target lists must not exceed {KernFeatureFlagsConstants.MaxTargetEntries} entries.";
            return false;
        }

        parsed = new EnableArgs(flagName, percentage, roles, users);
        return true;
    }

    private static bool TryReadOptionValue(
        IReadOnlyList<string> args,
        ref int index,
        string optionName,
        out string? value,
        out string? error)
    {
        string arg = args[index];
        error = null;
        value = null;

        if (string.Equals(arg, optionName, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Count)
            {
                error = $"Missing value for '{optionName}'. Usage: feature:enable <flag> [--percentage N] [--role R] [--user U].";
                return true;
            }

            index++;
            value = args[index];
            return true;
        }

        string prefix = optionName + "=";
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = arg[prefix.Length..];
            return true;
        }

        return false;
    }

    private readonly record struct EnableArgs(
        string FlagName,
        int? Percentage,
        IReadOnlyList<string> Roles,
        IReadOnlyList<string> Users);
}
