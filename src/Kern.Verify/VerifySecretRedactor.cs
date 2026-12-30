using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Kern.Verify;

/// <summary>
/// Redacts secrets, credentials, cookies, and authorization tokens from verification reports (Rule 14).
/// </summary>
public static partial class VerifySecretRedactor
{
    public const string RedactedPlaceholder = "[REDACTED]";

    private static readonly FrozenSet<string> _sensitiveKeys = FrozenSet.ToFrozenSet(
        [
            "authorization",
            "proxy-authorization",
            "cookie",
            "set-cookie",
            "x-api-key",
            "x-auth-token",
            "password",
            "pwd",
            "secret",
            "token",
            "connectionstring",
            "connection_string",
            "database_url",
            "api_key",
            "apikey",
        ],
        StringComparer.OrdinalIgnoreCase);

    public static string RedactValue(string key, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (IsSensitiveKey(key))
        {
            return RedactedPlaceholder;
        }

        return RedactText(value);
    }

    public static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string redacted = ConnectionStringPasswordRegex().Replace(text, $"$1{RedactedPlaceholder}");
        redacted = BearerTokenRegex().Replace(redacted, $"$1{RedactedPlaceholder}");
        redacted = UriCredentialsRegex().Replace(redacted, $"$1{RedactedPlaceholder}@");
        return redacted;
    }

    public static bool IsSensitiveKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (_sensitiveKeys.Contains(key))
        {
            return true;
        }

        return key.Contains("password", StringComparison.OrdinalIgnoreCase)
            || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || key.Contains("token", StringComparison.OrdinalIgnoreCase)
            || key.Contains("cookie", StringComparison.OrdinalIgnoreCase)
            || key.Contains("apikey", StringComparison.OrdinalIgnoreCase)
            || key.Contains("api-key", StringComparison.OrdinalIgnoreCase)
            || key.Contains("connectionstring", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"(?i)((?:Password|Pwd)\s*=\s*)([^;""'\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringPasswordRegex();

    [GeneratedRegex(@"(?i)(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)", RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?i)([a-z][a-z0-9+.-]*://[^/\s:@]+:)([^/\s@]+)@", RegexOptions.CultureInvariant)]
    private static partial Regex UriCredentialsRegex();
}
