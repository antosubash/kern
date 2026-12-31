using System.Text.RegularExpressions;

namespace Kern.Core.Features;

/// <summary>
/// Strict validators for feature flag definitions, targeting rules, and options (Rule 11).
/// Never echoes raw user identifiers in error messages (Rule 14).
/// </summary>
public static partial class KernFeatureFlagValidation
{
    public static bool TryValidateName(string? name, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Feature flag name must not be blank.";
            return false;
        }

        if (name.Length > KernFeatureFlagsConstants.MaxNameLength)
        {
            error = $"Feature flag name must not exceed {KernFeatureFlagsConstants.MaxNameLength} characters.";
            return false;
        }

        if (!FlagNameRegex().IsMatch(name))
        {
            error = $"Feature flag name '{name}' is invalid. Expected lowercase letters, digits, '.', '-', or '_', starting with a letter.";
            return false;
        }

        error = null;
        return true;
    }

    public static void ValidateName(string name)
    {
        if (!TryValidateName(name, out string? error))
        {
            throw new ArgumentException(error, nameof(name));
        }
    }

    public static bool TryValidatePercentage(int percentage, out string? error)
    {
        if (percentage is < 0 or > 100)
        {
            error = $"Percentage must be between 0 and 100 inclusive, got {percentage}.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryValidateDescription(string? description, out string? error)
    {
        if (description is null)
        {
            error = null;
            return true;
        }

        if (description.Length > KernFeatureFlagsConstants.MaxDescriptionLength)
        {
            error = $"Description must not exceed {KernFeatureFlagsConstants.MaxDescriptionLength} characters.";
            return false;
        }

        if (ContainsControlCharacter(description))
        {
            error = "Description must not contain control characters.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryValidateTargetEntry(string? value, string kind, out string? error)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            error = $"Target {kind} must not be blank.";
            return false;
        }

        if (value.Length > KernFeatureFlagsConstants.MaxTargetEntryLength)
        {
            error = $"Target {kind} must not exceed {KernFeatureFlagsConstants.MaxTargetEntryLength} characters.";
            return false;
        }

        if (ContainsControlCharacter(value) || value.Any(char.IsWhiteSpace))
        {
            error = $"Target {kind} must not contain whitespace or control characters.";
            return false;
        }

        error = null;
        return true;
    }

    public static void ValidateDefinition(FeatureFlagDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (!TryValidateName(definition.Name, out string? nameError))
        {
            throw new ArgumentException(nameError, nameof(definition));
        }

        if (!TryValidatePercentage(definition.Percentage, out string? pctError))
        {
            throw new ArgumentException(pctError, nameof(definition));
        }

        if (!TryValidateDescription(definition.Description, out string? descError))
        {
            throw new ArgumentException(descError, nameof(definition));
        }

        ValidateTargetList(definition.AllowedUsers, "user", nameof(definition));
        ValidateTargetList(definition.AllowedRoles, "role", nameof(definition));
    }

    public static IReadOnlyList<string> CollectErrors(KernFeatureFlagsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [.. options.DeclarationErrors];

        if (options.CacheTtl <= TimeSpan.Zero || options.CacheTtl > KernFeatureFlagsConstants.MaxCacheTtl)
        {
            errors.Add(
                $"FeatureFlags.CacheTtl must be greater than zero and at most {KernFeatureFlagsConstants.MaxCacheTtl.TotalHours:0} hours.");
        }

        return errors;
    }

    private static void ValidateTargetList(IReadOnlyList<string>? entries, string kind, string paramName)
    {
        if (entries is null)
        {
            return;
        }

        if (entries.Count > KernFeatureFlagsConstants.MaxTargetEntries)
        {
            throw new ArgumentException(
                $"Target {kind} list must not exceed {KernFeatureFlagsConstants.MaxTargetEntries} entries.",
                paramName);
        }

        foreach (string entry in entries)
        {
            if (!TryValidateTargetEntry(entry, kind, out string? error))
            {
                throw new ArgumentException(error, paramName);
            }
        }
    }

    private static bool ContainsControlCharacter(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex FlagNameRegex();
}
