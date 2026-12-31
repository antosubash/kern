using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Data.Outbox;

namespace Kern.Realtime.Outbox;

public sealed record RealtimeOutboxPayload(
    string Channel,
    string EventName,
    JsonElement? Payload = null);

public sealed class RealtimeOutboxHandler : IOutboxHandler
{
    public const string OutboxKind = "realtime";

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly IKernBroadcaster _broadcaster;

    public RealtimeOutboxHandler(IKernBroadcaster broadcaster)
    {
        ArgumentNullException.ThrowIfNull(broadcaster);
        _broadcaster = broadcaster;
    }

    public string Kind => OutboxKind;

    public async Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        RealtimeOutboxPayload payload = JsonSerializer.Deserialize<RealtimeOutboxPayload>(
            message.PayloadJson,
            SerializerOptions)
            ?? throw new JsonException("Realtime outbox payload deserialized to null.");

        if (!KernRealtimeValidator.IsValidChannelName(payload.Channel))
        {
            throw new InvalidOperationException("Realtime outbox payload contains an invalid channel name.");
        }

        if (!KernRealtimeValidator.IsValidEventName(payload.EventName))
        {
            throw new InvalidOperationException("Realtime outbox payload contains an invalid event name.");
        }

        object? eventPayload = payload.Payload is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } element
            ? element
            : null;

        if (eventPayload is null && string.Equals(payload.EventName, "invalidate", StringComparison.Ordinal))
        {
            await _broadcaster.InvalidateAsync(payload.Channel, cancellationToken);
            return;
        }

        await _broadcaster.BroadcastAsync(payload.Channel, payload.EventName, eventPayload, cancellationToken);
    }
}
