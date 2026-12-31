using System.Text.Json.Serialization;

namespace Kern.Core.Notifications;

/// <summary>
/// Canonical channel names and Data Protection cursor purpose shared by Kern notifications.
/// </summary>
public static class KernNotificationDefaults
{
    public const string DatabaseChannel = "database";
    public const string MailChannel = "mail";
    public const string RealtimeChannel = "realtime";
    public const string CursorPurpose = "kern.notifications";
    public const string DefaultQueueName = "default";
}

/// <summary>
/// Identifies a notification recipient across database, mail, and realtime channels.
/// Never log <see cref="Email"/> or raw <see cref="UserId"/> in telemetry (Rule 14).
/// </summary>
public sealed record NotificationRecipient
{
    [JsonConstructor]
    public NotificationRecipient(string userId, string? email = null, string? displayName = null)
    {
        UserId = userId;
        Email = email;
        DisplayName = displayName;
    }

    public string UserId { get; init; }

    public string? Email { get; init; }

    public string? DisplayName { get; init; }
}

/// <summary>
/// Serializable notification payload delivered across channels, durable queues, and the transactional outbox.
/// </summary>
public sealed record NotificationEnvelope
{
    [JsonConstructor]
    public NotificationEnvelope(
        Guid notificationId,
        NotificationRecipient recipient,
        string type,
        string title,
        string body,
        string? href = null,
        IReadOnlyDictionary<string, string>? data = null,
        DateTimeOffset createdAt = default)
    {
        NotificationId = notificationId;
        Recipient = recipient;
        Type = type;
        Title = title;
        Body = body;
        Href = href;
        Data = data;
        CreatedAt = createdAt;
    }

    public Guid NotificationId { get; init; }

    public NotificationRecipient Recipient { get; init; }

    public string Type { get; init; }

    public string Title { get; init; }

    public string Body { get; init; }

    public string? Href { get; init; }

    public IReadOnlyDictionary<string, string>? Data { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// Persisted notification record returned from <see cref="INotificationStore"/> queries.
/// </summary>
public sealed record NotificationRecord
{
    [JsonConstructor]
    public NotificationRecord(
        Guid id,
        string recipientId,
        string type,
        string title,
        string body,
        string? href,
        IReadOnlyDictionary<string, string> data,
        DateTimeOffset? readAt,
        DateTimeOffset createdAt)
    {
        Id = id;
        RecipientId = recipientId;
        Type = type;
        Title = title;
        Body = body;
        Href = href;
        Data = data;
        ReadAt = readAt;
        CreatedAt = createdAt;
    }

    public Guid Id { get; init; }

    public string RecipientId { get; init; }

    public string Type { get; init; }

    public string Title { get; init; }

    public string Body { get; init; }

    public string? Href { get; init; }

    public IReadOnlyDictionary<string, string> Data { get; init; }

    public DateTimeOffset? ReadAt { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public bool IsRead => ReadAt is not null;
}

/// <summary>
/// Per-user delivery preference controlling whether a notification channel is enabled.
/// Channels default to enabled until explicitly opted out.
/// </summary>
public sealed record NotificationPreference
{
    [JsonConstructor]
    public NotificationPreference(
        string recipientId,
        string channel,
        bool enabled,
        DateTimeOffset updatedAt)
    {
        RecipientId = recipientId;
        Channel = channel;
        Enabled = enabled;
        UpdatedAt = updatedAt;
    }

    public string RecipientId { get; init; }

    public string Channel { get; init; }

    public bool Enabled { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Per-channel outcome emitted by <see cref="IKernNotifier"/>.
/// </summary>
public enum NotificationDeliveryStatus
{
    Delivered = 0,
    Queued = 1,
    SkippedOptOut = 2,
}

/// <summary>
/// Outcome for a single notification channel delivery or queue enqueue.
/// </summary>
public sealed record NotificationChannelResult(
    string Channel,
    NotificationDeliveryStatus Status,
    long? JobId = null);

/// <summary>
/// Aggregate dispatch outcome for a notification across its resolved channels.
/// </summary>
public sealed record NotificationDispatchResult(
    Guid NotificationId,
    IReadOnlyList<NotificationChannelResult> Channels);

/// <summary>
/// Per-dispatch overrides for queue routing, delay, deduplication, and immediate delivery.
/// </summary>
public sealed class KernNotificationDispatchOptions
{
    public string? Queue { get; set; }

    public TimeSpan? Delay { get; set; }

    public string? DeduplicationKey { get; set; }

    /// <summary>
    /// When <see langword="true"/>, bypasses durable queue dispatch and delivers directly in the current scope.
    /// </summary>
    public bool Immediate { get; set; }
}
