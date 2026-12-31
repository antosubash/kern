using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Core.Notifications;
using Kern.Data.Outbox;

namespace Kern.Data.Notifications.Outbox;

public sealed record NotificationOutboxPayload(
    NotificationEnvelope Envelope,
    IReadOnlyList<string>? Channels = null,
    string? Queue = null,
    TimeSpan? Delay = null,
    string? DeduplicationKey = null);

/// <summary>
/// Relays committed transactional outbox notification rows through <see cref="IKernNotifier"/>
/// using deterministic deduplication keys for at-least-once multi-node safety.
/// </summary>
public sealed class NotificationOutboxHandler : IOutboxHandler
{
    public const string OutboxKind = "notification";

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly IKernNotifier _notifier;

    public NotificationOutboxHandler(IKernNotifier notifier)
    {
        ArgumentNullException.ThrowIfNull(notifier);
        _notifier = notifier;
    }

    public string Kind => OutboxKind;

    public async Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        NotificationOutboxPayload payload = JsonSerializer.Deserialize<NotificationOutboxPayload>(
            message.PayloadJson,
            SerializerOptions)
            ?? throw new JsonException("Notification outbox payload deserialized to null.");

        KernNotificationDispatchOptions dispatchOptions = new()
        {
            Queue = payload.Queue,
            Delay = payload.Delay,
            DeduplicationKey = string.IsNullOrWhiteSpace(payload.DeduplicationKey)
                ? $"outbox:{message.Id}"
                : payload.DeduplicationKey,
        };

        _ = await _notifier.SendAsync(payload.Envelope, payload.Channels, dispatchOptions, cancellationToken);
    }
}
