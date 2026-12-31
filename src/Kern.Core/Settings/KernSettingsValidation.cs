using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kern.Core.Settings;

/// <summary>
/// Strict input validation, JSON serializer options, and Rule 14 redaction helpers for settings.
/// </summary>
public static class KernSettingsValidation
{
    public const int MaxKeyLength = 128;
    public const int MaxScopeIdLength = 256;
    public const int MaxDescriptionLength = 512;
    public const int MaxValueJsonBytes = 16 * 1024;
    public const string MaskedSecretValue = "********";

    public static JsonSerializerOptions SerializerOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static bool TryValidateKey(string? key, out string? error)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            error = "Setting key must not be blank.";
            return false;
        }

        if (!string.Equals(key, key.Trim(), StringComparison.Ordinal))
        {
            error = "Setting key must not have leading or trailing whitespace.";
            return false;
        }

        if (key.Length > MaxKeyLength)
        {
            error = $"Setting key must be at most {MaxKeyLength} characters.";
            return false;
        }

        if (!IsLowerAlphaNumeric(key[0]))
        {
            error = "Setting key must start with a lowercase ASCII letter or digit.";
            return false;
        }

        bool previousSeparator = false;
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (IsLowerAlphaNumeric(c))
            {
                previousSeparator = false;
                continue;
            }

            if (c is '.' or '-' or '_')
            {
                if (previousSeparator || i == key.Length - 1)
                {
                    error = "Setting key must not end with a separator or contain consecutive separators.";
                    return false;
                }

                previousSeparator = true;
                continue;
            }

            error = "Setting key may contain only lowercase ASCII letters, digits, '.', '-', and '_'.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryValidateScopeId(SettingScope scope, string? scopeId, out string? error)
    {
        if (scope == SettingScope.Global)
        {
            if (string.IsNullOrEmpty(scopeId))
            {
                error = null;
                return true;
            }

            error = "Global settings must have an empty scope identifier.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(scopeId))
        {
            error = "User setting scope identifier must not be blank.";
            return false;
        }

        if (!string.Equals(scopeId, scopeId.Trim(), StringComparison.Ordinal))
        {
            error = "User setting scope identifier must not have leading or trailing whitespace.";
            return false;
        }

        if (scopeId.Length > MaxScopeIdLength)
        {
            error = $"User setting scope identifier must be at most {MaxScopeIdLength} characters.";
            return false;
        }

        foreach (char c in scopeId)
        {
            if (char.IsControl(c))
            {
                error = "User setting scope identifier must not contain control characters.";
                return false;
            }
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

        if (description.Length > MaxDescriptionLength)
        {
            error = $"Description must be at most {MaxDescriptionLength} characters.";
            return false;
        }

        foreach (char c in description)
        {
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
            {
                error = "Description must not contain control characters.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static bool TryValidateValueJson(string? valueJson, out string? error)
    {
        if (valueJson is null)
        {
            error = "Setting value JSON must not be null.";
            return false;
        }

        int byteCount = Encoding.UTF8.GetByteCount(valueJson);
        if (byteCount > MaxValueJsonBytes)
        {
            error = $"Setting value exceeds maximum size of {MaxValueJsonBytes} bytes.";
            return false;
        }

        error = null;
        return true;
    }

    public static void ValidateKey(string key, string paramName)
    {
        if (!TryValidateKey(key, out string? error))
        {
            throw new ArgumentException(error, paramName);
        }
    }

    public static void ValidateScopeId(SettingScope scope, string scopeId, string paramName)
    {
        if (!TryValidateScopeId(scope, scopeId, out string? error))
        {
            throw new ArgumentException(error, paramName);
        }
    }

    /// <summary>
    /// Converts a C# PascalCase member identifier into a canonical dot-separated lowercase setting key
    /// (for example, <c>DefaultPageSize</c> -&gt; <c>default.page.size</c>).
    /// </summary>
    public static string ToCanonicalKey(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);

        StringBuilder sb = new(identifier.Length + 4);
        for (int i = 0; i < identifier.Length; i++)
        {
            char c = identifier[i];
            if (c == '_')
            {
                if (sb.Length > 0 && sb[^1] != '.')
                {
                    sb.Append('.');
                }

                continue;
            }

            if (char.IsUpper(c))
            {
                if (i > 0 && sb.Length > 0 && sb[^1] != '.')
                {
                    char prev = identifier[i - 1];
                    bool nextIsLower = i + 1 < identifier.Length && char.IsLower(identifier[i + 1]);
                    if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextIsLower))
                    {
                        sb.Append('.');
                    }
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Computes a stable SHA-256 hex digest of a user or actor identifier so raw identifiers never
    /// appear in cache keyspaces, audit columns, or telemetry (Rule 14).
    /// </summary>
    public static string HashIdentifier(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identifier));
        return Convert.ToHexStringLower(hash);
    }

    private static bool IsLowerAlphaNumeric(char c) =>
        (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
}
