using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Kern.Jobs;

/// <summary>
/// Redacts secrets, credentials, tokens, and payload fragments from job failure messages and
/// computes SHA-256 hashes for unique/deduplication keys emitted in telemetry (Rule 14).
/// </summary>
public static partial class KernJobRedactor
{
    public const int MaxMessageLength = 512;
    public const int TelemetryHashPrefixLength = 16;

    public static string RedactMessage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Job execution failed.";
        }

        string singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        string redacted = BearerTokenRegex().Replace(singleLine, "$1[REDACTED]");
        redacted = KeyValueSecretRegex().Replace(redacted, "$1[REDACTED]");
        redacted = KernTokenPrefixRegex().Replace(redacted, "$1[REDACTED]");
        redacted = HeaderSecretRegex().Replace(redacted, "$1[REDACTED]");
        redacted = ConnectionPasswordRegex().Replace(redacted, "$1[REDACTED]");
        redacted = LongHexRegex().Replace(redacted, "[REDACTED]");
        redacted = JsonObjectRegex().Replace(redacted, "[REDACTED_JSON]");

        return redacted.Length > MaxMessageLength
            ? string.Concat(redacted.AsSpan(0, MaxMessageLength), "…")
            : redacted;
    }

    public static string ComputeKeyHash(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexStringLower(hash);
    }

    public static string ComputeTelemetryHash(string value) =>
        ComputeKeyHash(value)[..TelemetryHashPrefixLength];

    [GeneratedRegex(
        @"(?i)(\bBearer\s+)[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(
        @"(?i)((?:password|pwd|passwd|access[-_]?key|secret[-_]?key|api[-_]?key|client[-_]?secret|session[-_]?key|session[-_]?hash|data[-_]?protection[-_]?key|csrf[-_]?token|token)\s*[:=]\s*)([^;""'\s,}]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(
        @"(kern_(?:pat|ev|pr)_)[A-Za-z0-9\-_]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex KernTokenPrefixRegex();

    [GeneratedRegex(
        @"(?i)((?:Cookie|Set-Cookie|Authorization|X-API-Key)\s*:\s*)([^;\r\n]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex HeaderSecretRegex();

    [GeneratedRegex(
        @"(?i)(Password\s*=\s*)([^;]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionPasswordRegex();

    [GeneratedRegex(
        @"\b[A-Fa-f0-9]{48,}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex LongHexRegex();

    [GeneratedRegex(
        @"\{[^{}]{0,2048}\}",
        RegexOptions.CultureInvariant)]
    private static partial Regex JsonObjectRegex();
}
