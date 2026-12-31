using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Kern.Core.Notifications.Sms;

/// <summary>
/// Fail-fast startup and runtime validation for Kern SMS options and messages.
/// Validation errors never echo phone numbers, message bodies, or API keys (Rules 11, 14, and 20).
/// </summary>
public static partial class KernSmsValidator
{
    private const int _maxMetadataKeyLength = 128;
    private const int _maxMetadataValueLength = 1024;
    private const int _maxMetadataEntries = 32;

    [GeneratedRegex(@"\A\+[1-9][0-9]{1,14}\z", RegexOptions.CultureInvariant)]
    private static partial Regex E164Pattern();

    [GeneratedRegex(@"\A[A-Za-z0-9!#$%&'*+\-.^_`|~]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex HttpTokenPattern();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="phoneNumber"/> is a valid E.164 phone number
    /// (<c>+</c> followed by 2 to 15 ASCII digits, starting with 1-9).
    /// </summary>
    public static bool IsValidE164(string? phoneNumber) =>
        !string.IsNullOrWhiteSpace(phoneNumber) &&
        E164Pattern().IsMatch(phoneNumber);

    /// <summary>
    /// Computes a non-reversible lowercase hex SHA-256 hash of a phone number for redacted telemetry (Rule 14).
    /// </summary>
    public static string ComputePhoneHash(string phoneNumber)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber))
        {
            return string.Empty;
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(phoneNumber.Trim()));
        return Convert.ToHexStringLower(digest);
    }

    public static IReadOnlyList<string> CollectErrors(KernSmsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        bool isInMemory = string.Equals(options.Driver, KernSmsOptions.InMemoryDriver, StringComparison.OrdinalIgnoreCase);
        bool isHttpApi = string.Equals(options.Driver, KernSmsOptions.HttpApiDriver, StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(options.Driver))
        {
            errors.Add("KernSmsOptions.Driver must not be blank. Supported drivers: 'in-memory', 'http-api'.");
        }
        else if (!isInMemory && !isHttpApi)
        {
            errors.Add(
                $"Unknown SMS driver '{options.Driver}'. Supported drivers: '{KernSmsOptions.InMemoryDriver}', '{KernSmsOptions.HttpApiDriver}'.");
        }

        if (options.DefaultFrom is not null && !IsValidE164(options.DefaultFrom))
        {
            errors.Add("KernSmsOptions.DefaultFrom must be a valid E.164 phone number starting with '+' followed by 2 to 15 digits.");
        }

        if (options.Timeout <= TimeSpan.Zero)
        {
            errors.Add("KernSmsOptions.Timeout must be greater than zero.");
        }

        if (options.MaxBodyLength <= 0)
        {
            errors.Add("KernSmsOptions.MaxBodyLength must be greater than zero.");
        }

        if (isHttpApi)
        {
            ValidateHttpApiOptions(options, errors);
        }

        return errors;
    }

    public static void Validate(KernSmsOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    /// <summary>
    /// Validates and normalizes an outbound <see cref="SmsMessage"/>, applying <see cref="KernSmsOptions.DefaultFrom"/>
    /// when <see cref="SmsMessage.From"/> is omitted. Never echoes phone numbers or body content in exceptions (Rule 14).
    /// </summary>
    public static SmsMessage ValidateAndNormalizeMessage(SmsMessage message, KernSmsOptions options)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(options);

        string to = message.To?.Trim() ?? string.Empty;
        if (!IsValidE164(to))
        {
            throw new ArgumentException(
                "SMS recipient phone number must be a valid E.164 number starting with '+' followed by 2 to 15 digits.",
                nameof(message));
        }

        string? rawFrom = string.IsNullOrWhiteSpace(message.From) ? options.DefaultFrom : message.From;
        string? from = null;
        if (rawFrom is not null)
        {
            from = rawFrom.Trim();
            if (!IsValidE164(from))
            {
                throw new ArgumentException(
                    "SMS sender phone number must be a valid E.164 number starting with '+' followed by 2 to 15 digits.",
                    nameof(message));
            }
        }

        if (string.IsNullOrWhiteSpace(message.Body))
        {
            throw new ArgumentException("SMS message body must not be blank.", nameof(message));
        }

        if (message.Body.Length > options.MaxBodyLength)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SMS message body exceeds the maximum length of {options.MaxBodyLength} characters."),
                nameof(message));
        }

        IReadOnlyDictionary<string, string>? metadata = ValidateAndCopyMetadata(message.Metadata);
        return new SmsMessage(to, message.Body, from, metadata);
    }

    private static void ValidateHttpApiOptions(KernSmsOptions options, List<string> errors)
    {
        if (options.HttpEndpoint is null)
        {
            errors.Add("KernSmsOptions.HttpEndpoint is required when using the 'http-api' SMS driver.");
        }
        else
        {
            if (!options.HttpEndpoint.IsAbsoluteUri ||
                !string.Equals(options.HttpEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("KernSmsOptions.HttpEndpoint must be an absolute HTTPS URI.");
            }

            if (options.HttpEndpoint.IsAbsoluteUri && !string.IsNullOrEmpty(options.HttpEndpoint.UserInfo))
            {
                errors.Add("KernSmsOptions.HttpEndpoint must not include embedded credentials.");
            }
        }

        if (string.IsNullOrWhiteSpace(options.HttpApiKey))
        {
            errors.Add("KernSmsOptions.HttpApiKey is required when using the 'http-api' SMS driver.");
        }
        else if (ContainsControlCharacters(options.HttpApiKey))
        {
            errors.Add("KernSmsOptions.HttpApiKey must not contain control characters.");
        }

        if (string.IsNullOrWhiteSpace(options.HttpAuthHeader) || !HttpTokenPattern().IsMatch(options.HttpAuthHeader))
        {
            errors.Add("KernSmsOptions.HttpAuthHeader must be a valid HTTP header name.");
        }
        else if (IsDisallowedAuthHeader(options.HttpAuthHeader))
        {
            errors.Add("KernSmsOptions.HttpAuthHeader must not be a reserved content or transport header.");
        }

        if (!string.IsNullOrEmpty(options.HttpAuthScheme) && !HttpTokenPattern().IsMatch(options.HttpAuthScheme))
        {
            errors.Add("KernSmsOptions.HttpAuthScheme must be a valid HTTP authentication scheme token.");
        }
    }

    private static bool IsDisallowedAuthHeader(string headerName) =>
        headerName.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(headerName, "Host", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(headerName, "Accept", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string>? ValidateAndCopyMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }

        if (metadata.Count > _maxMetadataEntries)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SMS metadata must not exceed {_maxMetadataEntries} entries."),
                nameof(metadata));
        }

        Dictionary<string, string> copy = new(metadata.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in metadata)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > _maxMetadataKeyLength || ContainsControlCharacters(pair.Key))
            {
                throw new ArgumentException("SMS metadata keys must be non-blank and free of control characters.", nameof(metadata));
            }

            if (pair.Value is null || pair.Value.Length > _maxMetadataValueLength)
            {
                throw new ArgumentException("SMS metadata values must be non-null and within the maximum length.", nameof(metadata));
            }

            copy[pair.Key] = pair.Value;
        }

        return copy;
    }

    private static bool ContainsControlCharacters(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]))
            {
                return true;
            }
        }

        return false;
    }
}
