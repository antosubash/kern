using System.Text.RegularExpressions;

namespace Kern.Core.Health;

/// <summary>
/// Redacts connection string passwords, bearer/basic tokens, URI credentials, API keys,
/// sensitive headers, long hex secrets, and email addresses from readiness and doctor output (Rule 14).
/// </summary>
public static partial class KernDoctorRedactor
{
    public const string RedactedPlaceholder = "[REDACTED]";
    public const int DefaultMaxLength = 240;

    public static string Redact(string? value, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string redacted = ConnectionStringSecretRegex().Replace(value, $"$1{RedactedPlaceholder}");
        redacted = HeaderLineSecretRegex().Replace(redacted, $"$1{RedactedPlaceholder}");
        redacted = AuthSchemeTokenRegex().Replace(redacted, $"$1{RedactedPlaceholder}");
        redacted = UriCredentialsRegex().Replace(redacted, $"$1{RedactedPlaceholder}@");
        redacted = KeyValueSecretRegex().Replace(redacted, $"$1{RedactedPlaceholder}");
        redacted = KernTokenPrefixRegex().Replace(redacted, $"$1{RedactedPlaceholder}");
        redacted = ProviderApiKeyRegex().Replace(redacted, RedactedPlaceholder);
        redacted = EmailAddressRegex().Replace(redacted, RedactedPlaceholder);
        redacted = LongHexSecretRegex().Replace(redacted, RedactedPlaceholder);

        if (maxLength > 0 && redacted.Length > maxLength)
        {
            return string.Concat(redacted.AsSpan(0, maxLength), "…");
        }

        return redacted;
    }

    [GeneratedRegex(@"(?i)((?:Password|Pwd)\s*=\s*)([^;""'\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringSecretRegex();

    [GeneratedRegex(@"(?i)((?:Cookie|Set-Cookie|Authorization|Proxy-Authorization|X-API-Key|X-Auth-Token|X-Postmark-Server-Token)\s*:\s*)([^\r\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderLineSecretRegex();

    [GeneratedRegex(@"(?i)(\b(?:Bearer|Basic)\s+)([A-Za-z0-9\-._~+/]+=*)", RegexOptions.CultureInvariant)]
    private static partial Regex AuthSchemeTokenRegex();

    [GeneratedRegex(@"(?i)([a-z][a-z0-9+.-]*://[^/\s:@]+:)([^/\s@]+)@", RegexOptions.CultureInvariant)]
    private static partial Regex UriCredentialsRegex();

    [GeneratedRegex(@"(?i)(\b(?:access[-_]?key|secret[-_]?key|api[-_]?key|apikey|client[-_]?secret|signing[-_]?secret|session[-_]?key|session[-_]?hash|data[-_]?protection[-_]?key|csrf[-_]?token|connection[-_]?string|database[-_]?url|token|secret)\s*[:=]\s*)([^;""'\s,}]+)", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"(kern_(?:pat|ev|pr)_)[A-Za-z0-9\-_]+", RegexOptions.CultureInvariant)]
    private static partial Regex KernTokenPrefixRegex();

    [GeneratedRegex(@"\b(?:(?:sk|pk|re|whsec|ghp|gho|ghs|xoxb|xoxp)[-_][A-Za-z0-9\-_]{8,}|AKIA[0-9A-Z]{16})\b", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderApiKeyRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailAddressRegex();

    [GeneratedRegex(@"\b[A-Fa-f0-9]{48,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex LongHexSecretRegex();
}
