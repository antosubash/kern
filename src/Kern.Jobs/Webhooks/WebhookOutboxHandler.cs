using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Core.Webhooks;
using Kern.Data.Outbox;

namespace Kern.Jobs.Webhooks;

/// <summary>
/// Outbox payload staged when dispatching an outgoing webhook inside a database transaction.
/// </summary>
public sealed record WebhookOutboxPayload(
    string EventType,
    string PayloadJson,
    string? DedupKey = null);

/// <summary>
/// Relays committed transactional outbox webhook rows to <see cref="KernWebhookDispatcher"/>
/// with deterministic deduplication keys for at-least-once multi-node safety.
/// </summary>
public sealed class WebhookOutboxHandler : IOutboxHandler
{
    public const string OutboxKind = WebhookDefaults.OutboxKind;

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly KernWebhookDispatcher _dispatcher;

    public WebhookOutboxHandler(KernWebhookDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
    }

    public string Kind => OutboxKind;

    public async Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        WebhookOutboxPayload payload = JsonSerializer.Deserialize<WebhookOutboxPayload>(
            message.PayloadJson,
            SerializerOptions)
            ?? throw new JsonException("Webhook outbox payload deserialized to null.");

        string effectiveDedupKey = string.IsNullOrWhiteSpace(payload.DedupKey)
            ? $"outbox:{message.Id}"
            : payload.DedupKey;

        _ = await _dispatcher.DispatchDirectAsync(
            payload.EventType,
            payload.PayloadJson,
            effectiveDedupKey,
            cancellationToken);
    }
}
