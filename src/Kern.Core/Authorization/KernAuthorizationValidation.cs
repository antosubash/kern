namespace Kern.Core.Authorization;

/// <summary>
/// Validates authorization policy names and capability action keys against Kern's fail-closed rules.
/// </summary>
public static class KernAuthorizationValidation
{
    public const int MaxPolicyNameLength = 128;

    public static void ValidatePolicyName(string? policyName, string paramName)
    {
        if (!TryValidatePolicyName(policyName, out string? error))
        {
            throw new ArgumentException(error, paramName);
        }
    }

    public static bool TryValidatePolicyName(string? policyName, out string? error)
    {
        if (string.IsNullOrWhiteSpace(policyName))
        {
            error = "Authorization policy name must not be null, empty, or whitespace.";
            return false;
        }

        if (policyName.Length > MaxPolicyNameLength)
        {
            error = $"Authorization policy name must not exceed {MaxPolicyNameLength} characters.";
            return false;
        }

        if (policyName.Any(char.IsControl))
        {
            error = $"Authorization policy name '{SanitizeForError(policyName)}' must not contain control characters.";
            return false;
        }

        if (!string.Equals(policyName, policyName.Trim(), StringComparison.Ordinal))
        {
            error = $"Authorization policy name '{policyName}' must not have leading or trailing whitespace.";
            return false;
        }

        error = null;
        return true;
    }

    private static string SanitizeForError(string value)
    {
        char[] sanitized = new char[Math.Min(value.Length, 64)];
        for (int index = 0; index < sanitized.Length; index++)
        {
            char current = value[index];
            sanitized[index] = char.IsControl(current) ? '?' : current;
        }

        return new string(sanitized);
    }
}
