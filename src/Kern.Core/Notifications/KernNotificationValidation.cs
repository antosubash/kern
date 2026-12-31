using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kern.Core.Pagination;

namespace Kern.Core.Notifications;

/// <summary>
/// Strict input validation, URL safety checks, and SHA-256 recipient hashing for Rule 11, 14, and 20 compliance.
/// </summary>
public static partial class KernNotificationValidation
{
    private const int _maxEmailLength = 320;
    private const int _maxDisplayNameLength = 200;
    private const int _maxChannelNameLength = 64;
    private const int _maxDataKeyLength = 128;

    private static readonly JsonSerializerOptions _dataSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [GeneratedRegex(@"\A[a-z][a-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelNamePattern();

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9._:-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NotificationTypePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex QueueNamePattern();

    /// <summary>
    /// Computes a non-reversible lowercase hex SHA-256 hash of a recipient identifier so raw user IDs
    /// never leak into traces, metrics, or logs (Rule 14).
    /// </summary>
    public static string ComputeRecipientHash(string recipientId)
    {
        if (string.IsNullOrWhiteSpace(recipientId))
        {
            return string.Empty;
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(recipientId.Trim()));
        return Convert.ToHexStringLower(digest);
    }

    public static bool IsValidChannelName(string? channel) =>
        !string.IsNullOrWhiteSpace(channel) &&
        channel.Length <= _maxChannelNameLength &&
        ChannelNamePattern().IsMatch(channel);

    public static bool IsValidQueueName(string? queueName) =>
        !string.IsNullOrWhiteSpace(queueName) &&
        QueueNamePattern().IsMatch(queueName);

    public static bool IsValidSafeHref(string? href, int maxLength)
    {
        if (href is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(href) || href.Length > maxLength || ContainsControlChars(href))
        {
            return false;
        }

        // Allow safe app-relative paths (reject protocol-relative "//" and backslash tricks).
        if (href[0] == '/')
        {
            return !href.StartsWith("//", StringComparison.Ordinal) &&
                !href.StartsWith("/\\", StringComparison.Ordinal);
        }

        if (Uri.TryCreate(href, UriKind.Absolute, out Uri? uri))
        {
            return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static string NormalizeChannelName(string channel)
    {
        if (!IsValidChannelName(channel))
        {
            throw new ArgumentException(
                "Notification channel name must match [a-z][a-z0-9._-]{0,63}.",
                nameof(channel));
        }

        return channel;
    }

    public static string ValidateRecipientId(string recipientId, KernNotificationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(recipientId))
        {
            throw new ArgumentException("Notification recipient ID must not be blank.", nameof(recipientId));
        }

        string trimmed = recipientId.Trim();
        if (trimmed.Length > options.MaxRecipientIdLength)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Notification recipient ID exceeds maximum length of {options.MaxRecipientIdLength} characters."),
                nameof(recipientId));
        }

        if (ContainsControlChars(trimmed))
        {
            throw new ArgumentException("Notification recipient ID must not contain control characters.", nameof(recipientId));
        }

        return trimmed;
    }

    public static NotificationRecipient ValidateAndNormalizeRecipient(
        NotificationRecipient recipient,
        KernNotificationOptions options)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(options);

        string userId = ValidateRecipientId(recipient.UserId, options);

        string? email = null;
        if (recipient.Email is not null)
        {
            email = recipient.Email.Trim();
            if (email.Length == 0 || email.Length > _maxEmailLength || ContainsControlChars(email) || !email.Contains('@', StringComparison.Ordinal))
            {
                throw new ArgumentException("Notification recipient email is invalid.", nameof(recipient));
            }
        }

        string? displayName = null;
        if (recipient.DisplayName is not null)
        {
            displayName = recipient.DisplayName.Trim();
            if (displayName.Length > _maxDisplayNameLength || ContainsControlChars(displayName))
            {
                throw new ArgumentException("Notification recipient display name is invalid.", nameof(recipient));
            }

            if (displayName.Length == 0)
            {
                displayName = null;
            }
        }

        return new NotificationRecipient(userId, email, displayName);
    }

    public static NotificationEnvelope ValidateAndNormalizeEnvelope(
        NotificationEnvelope envelope,
        KernNotificationOptions options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        NotificationRecipient recipient = ValidateAndNormalizeRecipient(envelope.Recipient, options);

        if (string.IsNullOrWhiteSpace(envelope.Type))
        {
            throw new ArgumentException("Notification type must not be blank.", nameof(envelope));
        }

        string type = envelope.Type.Trim();
        if (type.Length > options.MaxTypeLength || !NotificationTypePattern().IsMatch(type))
        {
            throw new ArgumentException(
                "Notification type must contain only ASCII letters, digits, '.', '_', ':', or '-' and fit within the configured max length.",
                nameof(envelope));
        }

        if (string.IsNullOrWhiteSpace(envelope.Title))
        {
            throw new ArgumentException("Notification title must not be blank.", nameof(envelope));
        }

        string title = envelope.Title.Trim();
        if (title.Length > options.MaxTitleLength || ContainsControlChars(title))
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Notification title must not contain control characters or exceed {options.MaxTitleLength} characters."),
                nameof(envelope));
        }

        if (string.IsNullOrWhiteSpace(envelope.Body))
        {
            throw new ArgumentException("Notification body must not be blank.", nameof(envelope));
        }

        string body = envelope.Body.Trim();
        if (body.Length > options.MaxBodyLength)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Notification body exceeds maximum length of {options.MaxBodyLength} characters."),
                nameof(envelope));
        }

        if (ContainsDisallowedControlChars(body, allowNewlinesAndTabs: true))
        {
            throw new ArgumentException("Notification body must not contain disallowed control characters.", nameof(envelope));
        }

        string? href = envelope.Href?.Trim();
        if (href is not null && href.Length == 0)
        {
            href = null;
        }

        if (!IsValidSafeHref(href, options.MaxHrefLength))
        {
            throw new ArgumentException(
                "Notification href must be a safe app-relative path ('/...') or absolute http/https URL within the configured max length.",
                nameof(envelope));
        }

        Dictionary<string, string>? validatedData = ValidateData(envelope.Data, options.MaxDataBytes);
        Guid notificationId = envelope.NotificationId == Guid.Empty ? Guid.CreateVersion7() : envelope.NotificationId;
        DateTimeOffset createdAt = envelope.CreatedAt == default ? timeProvider.GetUtcNow().ToUniversalTime() : envelope.CreatedAt.ToUniversalTime();

        return new NotificationEnvelope(notificationId, recipient, type, title, body, href, validatedData, createdAt);
    }

    public static NotificationRecord ValidateAndNormalizeRecord(
        NotificationRecord record,
        KernNotificationOptions options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (record.Id == Guid.Empty)
        {
            throw new ArgumentException("Notification ID must not be empty.", nameof(record));
        }

        NotificationEnvelope normalized = ValidateAndNormalizeEnvelope(
            new NotificationEnvelope(
                record.Id,
                new NotificationRecipient(record.RecipientId),
                record.Type,
                record.Title,
                record.Body,
                record.Href,
                record.Data,
                record.CreatedAt),
            options,
            timeProvider);

        IReadOnlyDictionary<string, string> data = normalized.Data ?? new Dictionary<string, string>(StringComparer.Ordinal);
        return new NotificationRecord(
            normalized.NotificationId,
            normalized.Recipient.UserId,
            normalized.Type,
            normalized.Title,
            normalized.Body,
            normalized.Href,
            data,
            record.ReadAt?.ToUniversalTime(),
            normalized.CreatedAt);
    }

    public static IReadOnlyList<string> ValidateAndResolveChannels(
        IReadOnlyList<string>? requestedChannels,
        KernNotificationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        IReadOnlyList<string> source = requestedChannels ?? options.DefaultChannels;
        if (source is null || source.Count == 0)
        {
            throw new ArgumentException("At least one notification channel must be specified.", nameof(requestedChannels));
        }

        if (source.Count > options.MaxChannelsPerNotification)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Notification channel count exceeds maximum of {options.MaxChannelsPerNotification}."),
                nameof(requestedChannels));
        }

        List<string> resolved = new(source.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int index = 0; index < source.Count; index++)
        {
            string normalized = NormalizeChannelName(source[index]);
            if (seen.Add(normalized))
            {
                resolved.Add(normalized);
            }
        }

        return resolved;
    }

    public static void ValidatePagination(int page, int perPage, KernNotificationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(perPage, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(perPage, options.MaxPageSize);
    }

    public static string SerializeDataJson(IReadOnlyDictionary<string, string>? data)
    {
        if (data is null || data.Count == 0)
        {
            return "{}";
        }

        return JsonSerializer.Serialize(data, _dataSerializerOptions);
    }

    public static IReadOnlyDictionary<string, string> DeserializeDataJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json, _dataSerializerOptions);
        return parsed is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(parsed, StringComparer.Ordinal);
    }

    public static IReadOnlyList<string> CollectOptionErrors(KernNotificationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        List<string> errors = [];

        if (options.DefaultChannels is null || options.DefaultChannels.Count == 0)
        {
            errors.Add("Notifications DefaultChannels must contain at least one channel.");
        }
        else
        {
            foreach (string channel in options.DefaultChannels)
            {
                if (!IsValidChannelName(channel))
                {
                    errors.Add($"Notifications DefaultChannels contains invalid channel name '{channel}'.");
                }
            }
        }

        if (!IsValidQueueName(options.QueueName))
        {
            errors.Add($"Notifications QueueName '{options.QueueName}' is invalid.");
        }

        if (options.MaxAttempts < 1)
        {
            errors.Add("Notifications MaxAttempts must be at least 1.");
        }

        if (options.MaxRecipientIdLength < 1)
        {
            errors.Add("Notifications MaxRecipientIdLength must be at least 1.");
        }

        if (options.MaxTypeLength < 1)
        {
            errors.Add("Notifications MaxTypeLength must be at least 1.");
        }

        if (options.MaxTitleLength < 1)
        {
            errors.Add("Notifications MaxTitleLength must be at least 1.");
        }

        if (options.MaxBodyLength < 1)
        {
            errors.Add("Notifications MaxBodyLength must be at least 1.");
        }

        if (options.MaxHrefLength < 1)
        {
            errors.Add("Notifications MaxHrefLength must be at least 1.");
        }

        if (options.MaxDataBytes < 2)
        {
            errors.Add("Notifications MaxDataBytes must be at least 2 bytes.");
        }

        if (options.MaxChannelsPerNotification < 1)
        {
            errors.Add("Notifications MaxChannelsPerNotification must be at least 1.");
        }

        if (options.DefaultPageSize < 1 || options.MaxPageSize < options.DefaultPageSize)
        {
            errors.Add("Notifications DefaultPageSize must be at least 1 and less than or equal to MaxPageSize.");
        }

        return errors;
    }

    private static Dictionary<string, string>? ValidateData(IReadOnlyDictionary<string, string>? data, int maxBytes)
    {
        if (data is null || data.Count == 0)
        {
            return null;
        }

        Dictionary<string, string> copy = new(data.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in data)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > _maxDataKeyLength || ContainsControlChars(pair.Key))
            {
                throw new ArgumentException("Notification data keys must be non-blank and within 128 characters without control characters.", nameof(data));
            }

            if (pair.Value is null || ContainsDisallowedControlChars(pair.Value, allowNewlinesAndTabs: true))
            {
                throw new ArgumentException("Notification data values must be non-null and free of disallowed control characters.", nameof(data));
            }

            copy[pair.Key] = pair.Value;
        }

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(copy, _dataSerializerOptions);
        if (utf8.Length > maxBytes)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Notification data payload exceeds maximum size of {maxBytes} bytes."),
                nameof(data));
        }

        return copy;
    }

    private static bool ContainsControlChars(string value) =>
        ContainsDisallowedControlChars(value, allowNewlinesAndTabs: false);

    private static bool ContainsDisallowedControlChars(string value, bool allowNewlinesAndTabs)
    {
        for (int index = 0; index < value.Length; index++)
        {
            char c = value[index];
            if (char.IsControl(c))
            {
                if (allowNewlinesAndTabs && (c == '\n' || c == '\r' || c == '\t'))
                {
                    continue;
                }

                return true;
            }
        }

        return false;
    }
}
