using System.Text.Json;
using Kern.Core.Notifications;

namespace Kern.Realtime.Notifications;

/// <summary>
/// Safe realtime notification payload pushed exclusively to the recipient's private channel (<c>users:{userId}</c>).
/// </summary>
public sealed record RealtimeNotificationPayload(
    Guid Id,
    string Type,
    string Title,
    string Body,
    string? Href,
    DateTimeOffset CreatedAt);

/// <summary>
/// Built-in <c>realtime</c> notification channel pushing notifications to private per-user channels
/// (<c>users:{userId}</c>) through <see cref="IKernBroadcaster"/>. Revoked sessions are aborted by
/// <c>KernRealtimeBridgeService</c> so they immediately stop receiving deliveries (Rule 15).
/// </summary>
public sealed class RealtimeNotificationChannel : INotificationChannel
{
    public const string EventName = "notification";

    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IKernBroadcaster _broadcaster;
    private readonly KernRealtimeOptions _realtimeOptions;

    public RealtimeNotificationChannel(IKernBroadcaster broadcaster, KernRealtimeOptions realtimeOptions)
    {
        ArgumentNullException.ThrowIfNull(broadcaster);
        ArgumentNullException.ThrowIfNull(realtimeOptions);

        _broadcaster = broadcaster;
        _realtimeOptions = realtimeOptions;
    }

    public string Name => KernNotificationDefaults.RealtimeChannel;

    public async Task SendAsync(NotificationEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        string channel = $"users:{envelope.Recipient.UserId}";
        if (!KernRealtimeValidator.IsValidChannelName(channel))
        {
            throw new ArgumentException(
                "Notification recipient ID cannot form a valid realtime user channel name.",
                nameof(envelope));
        }

        RealtimeNotificationPayload payload = new(
            envelope.NotificationId,
            envelope.Type,
            envelope.Title,
            envelope.Body,
            envelope.Href,
            envelope.CreatedAt);

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, _serializerOptions);
        if (payloadBytes.Length > _realtimeOptions.MaxPayloadBytes)
        {
            throw new InvalidOperationException(
                "Realtime notification payload exceeds the configured backplane payload byte limit.");
        }

        await _broadcaster.BroadcastAsync(channel, EventName, payload, cancellationToken);
    }
}
