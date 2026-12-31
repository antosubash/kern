using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kern.Core.Webhooks;

/// <summary>
/// Strict validation and Rule 14 redaction helpers for webhook endpoints, schemes, events, and payloads.
/// </summary>
public static partial class WebhookValidation
{
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SchemeNamePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderNamePattern();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._:-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex EventTypePattern();

    public static bool IsValidSchemeName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SchemeNamePattern().IsMatch(name);

    public static bool IsValidHeaderName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.Length <= 128 &&
        HeaderNamePattern().IsMatch(name);

#pragma warning disable CA1054 // Validates arbitrary raw URL strings from config, JSON, and storage without throwing.
    public static bool TryValidateEndpointUrl(
        string? rawUrl,
        bool allowInsecureHttp,
        out Uri? uri,
        out string? error)
#pragma warning restore CA1054
    {
        uri = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Webhook endpoint URL must not be empty or whitespace.";
            return false;
        }

        if (rawUrl.Length > WebhookDefaults.MaxUrlLength)
        {
            error = $"Webhook endpoint URL must not exceed {WebhookDefaults.MaxUrlLength} characters.";
            return false;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? parsed))
        {
            error = "Webhook endpoint URL must be a valid absolute URL.";
            return false;
        }

        bool isHttps = string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isHttp = string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        if (!isHttps && !(allowInsecureHttp && isHttp))
        {
            error = allowInsecureHttp
                ? "Webhook endpoint URL must use https:// or http://."
                : "Webhook endpoint URL must use https:// by default.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "Webhook endpoint URL must include a host.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "Webhook endpoint URL must not include embedded credentials.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.Fragment))
        {
            error = "Webhook endpoint URL must not include a URL fragment.";
            return false;
        }

        uri = parsed;
        error = null;
        return true;
    }

    public static bool TryValidateSecret(string? secret, out string? error)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            error = "Webhook signing secret must not be empty or whitespace.";
            return false;
        }

        if (secret.Length > WebhookDefaults.MaxSecretLength)
        {
            error = $"Webhook signing secret must not exceed {WebhookDefaults.MaxSecretLength} characters.";
            return false;
        }

        for (int i = 0; i < secret.Length; i++)
        {
            if (char.IsControl(secret[i]))
            {
                error = "Webhook signing secret must not contain control characters.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static bool TryValidateEventType(
        string? eventType,
        bool allowWildcard,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(eventType))
        {
            error = "Webhook event type must not be empty or whitespace.";
            return false;
        }

        if (allowWildcard && string.Equals(eventType, "*", StringComparison.Ordinal))
        {
            error = null;
            return true;
        }

        if (eventType.Length > WebhookDefaults.MaxEventNameLength)
        {
            error = $"Webhook event type must not exceed {WebhookDefaults.MaxEventNameLength} characters.";
            return false;
        }

        if (!EventTypePattern().IsMatch(eventType))
        {
            error = "Webhook event type must match '^[a-z0-9][a-z0-9._:-]*$'.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryValidateEventTypes(
        IReadOnlyList<string>? eventTypes,
        out IReadOnlyList<string> normalized,
        out string? error)
    {
        normalized = [];

        if (eventTypes is null || eventTypes.Count == 0)
        {
            error = "Webhook endpoint must subscribe to at least one event type.";
            return false;
        }

        if (eventTypes.Count > WebhookDefaults.MaxEventTypesPerEndpoint)
        {
            error = $"Webhook endpoint must not subscribe to more than {WebhookDefaults.MaxEventTypesPerEndpoint} event types.";
            return false;
        }

        HashSet<string> unique = new(StringComparer.Ordinal);
        List<string> list = new(eventTypes.Count);

        foreach (string eventType in eventTypes)
        {
            if (!TryValidateEventType(eventType, allowWildcard: true, out string? eventError))
            {
                error = eventError;
                return false;
            }

            if (unique.Add(eventType))
            {
                list.Add(eventType);
            }
        }

        normalized = list;
        error = null;
        return true;
    }

    public static bool TryValidatePayloadJson(
        string? payloadJson,
        int maxPayloadBytes,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            error = "Webhook payload JSON must not be empty or whitespace.";
            return false;
        }

        int byteCount = Encoding.UTF8.GetByteCount(payloadJson);
        if (byteCount > maxPayloadBytes)
        {
            error = $"Webhook payload JSON exceeds maximum size of {maxPayloadBytes} bytes.";
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payloadJson);
            _ = doc.RootElement.ValueKind;
        }
        catch (JsonException)
        {
            error = "Webhook payload must be valid JSON.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool EndpointMatchesEvent(IReadOnlyList<string> subscriptions, string eventType)
    {
        for (int i = 0; i < subscriptions.Count; i++)
        {
            string subscription = subscriptions[i];
            if (string.Equals(subscription, "*", StringComparison.Ordinal) ||
                string.Equals(subscription, eventType, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Strips user info, query string, and fragment from a webhook URL so sensitive query tokens
    /// never leak into logs, traces, errors, or admin views (Rule 14).
    /// </summary>
#pragma warning disable CA1054, CA1055 // Accepts possibly invalid raw URL strings and returns display-safe redacted text or '[invalid-url]'.
    public static string RedactUrl(string? rawUrl)
#pragma warning restore CA1054, CA1055
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri))
        {
            return "[invalid-url]";
        }

        return uri.IsDefaultPort
            ? $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}"
            : $"{uri.Scheme}://{uri.Host}:{uri.Port}{uri.AbsolutePath}";
    }

    /// <summary>
    /// Restricts stored error identifiers to short ASCII-safe tokens so response bodies or PII
    /// never enter delivery records or telemetry (Rule 14).
    /// </summary>
    public static string? SanitizeErrorType(string? errorType)
    {
        if (string.IsNullOrWhiteSpace(errorType))
        {
            return null;
        }

        int length = Math.Min(errorType.Length, WebhookDefaults.MaxErrorTypeLength);
        char[] buffer = new char[length];
        int written = 0;
        for (int i = 0; i < length; i++)
        {
            char c = errorType[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            {
                buffer[written++] = c;
            }
        }

        return written == 0 ? "unknown_error" : new string(buffer, 0, written);
    }

    public static bool TryValidateDeliveryIdHeader(string? deliveryId, out string? error)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
        {
            error = "Webhook delivery ID header must not be empty or whitespace.";
            return false;
        }

        if (deliveryId.Length > WebhookDefaults.MaxDeliveryIdLength)
        {
            error = $"Webhook delivery ID header must not exceed {WebhookDefaults.MaxDeliveryIdLength} characters.";
            return false;
        }

        for (int i = 0; i < deliveryId.Length; i++)
        {
            if (char.IsControl(deliveryId[i]) || char.IsWhiteSpace(deliveryId[i]))
            {
                error = "Webhook delivery ID header must not contain whitespace or control characters.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static TimeSpan CalculateBackoff(int attempt, TimeSpan initialBackoff, TimeSpan maxBackoff)
    {
        int exponent = Math.Clamp(attempt - 1, 0, 30);
        double multiplier = Math.Pow(2, exponent);
        double candidateMs = initialBackoff.TotalMilliseconds * multiplier;
        double cappedMs = Math.Min(candidateMs, maxBackoff.TotalMilliseconds);
        if (double.IsNaN(cappedMs) || double.IsInfinity(cappedMs) || cappedMs < 0)
        {
            return maxBackoff;
        }

        return TimeSpan.FromMilliseconds(cappedMs);
    }

    public static bool IsRetryableStatusCode(int statusCode) =>
        statusCode == 408 || statusCode == 429 || (statusCode >= 500 && statusCode <= 599);

    public static string GetStatusClass(int? statusCode) => statusCode switch
    {
        null => "none",
        >= 100 and < 200 => "1xx",
        >= 200 and < 300 => "2xx",
        >= 300 and < 400 => "3xx",
        >= 400 and < 500 => "4xx",
        >= 500 and < 600 => "5xx",
        _ => "other",
    };
}
