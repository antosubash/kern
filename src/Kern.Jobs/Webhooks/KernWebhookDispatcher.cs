using System.Text.Json;
using Kern.Core.Webhooks;
using Kern.Data.Outbox;

namespace Kern.Jobs.Webhooks;

/// <summary>
/// Fans out outgoing webhook events to matching enabled endpoints via <see cref="IKernQueue"/>
/// or stages them atomically via <see cref="IKernOutbox"/> when <see cref="KernWebhookOptions.UseOutbox"/> is enabled.
/// </summary>
public sealed class KernWebhookDispatcher : IKernWebhookDispatcher
{
    private static readonly JsonSerializerOptions _payloadSerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly IWebhookStore _store;
    private readonly IKernQueue _queue;
    private readonly KernWebhookOptions _options;
    private readonly IKernOutbox? _outbox;

    public KernWebhookDispatcher(
        IWebhookStore store,
        IKernQueue queue,
        KernWebhookOptions options,
        IKernOutbox? outbox = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(options);

        _store = store;
        _queue = queue;
        _options = options;
        _outbox = outbox;
    }

    public Task<WebhookDispatchResult> DispatchAsync(
        string eventType,
        object payload,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        string payloadJson = JsonSerializer.Serialize(payload, _payloadSerializerOptions);
        return DispatchJsonAsync(eventType, payloadJson, dedupKey, cancellationToken);
    }

    public async Task<WebhookDispatchResult> DispatchJsonAsync(
        string eventType,
        string payloadJson,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!WebhookValidation.TryValidateEventType(eventType, allowWildcard: false, out string? eventError))
        {
            throw new ArgumentException(eventError, nameof(eventType));
        }

        if (!WebhookValidation.TryValidatePayloadJson(payloadJson, _options.MaxPayloadBytes, out string? payloadError))
        {
            throw new ArgumentException(payloadError, nameof(payloadJson));
        }

        if (dedupKey is not null && string.IsNullOrWhiteSpace(dedupKey))
        {
            throw new ArgumentException("Webhook deduplication key must not be empty or whitespace when specified.", nameof(dedupKey));
        }

        if (_options.UseOutbox && _outbox is not null)
        {
            _ = await _outbox.DispatchWebhookAsync(eventType, payloadJson, dedupKey: dedupKey, cancellationToken: cancellationToken);
            return new WebhookDispatchResult(Guid.CreateVersion7(), MatchedEndpoints: 0, DeliveryIds: []);
        }

        return await DispatchDirectAsync(eventType, payloadJson, dedupKey, cancellationToken);
    }

    internal async Task<WebhookDispatchResult> DispatchDirectAsync(
        string eventType,
        string payloadJson,
        string? dedupKey,
        CancellationToken cancellationToken)
    {
        await _store.EnsureSchemaAsync(cancellationToken);
        IReadOnlyList<WebhookEndpointRecord> endpoints = await _store.ListSubscribedEndpointsAsync(eventType, cancellationToken);
        Guid eventId = Guid.CreateVersion7();

        if (endpoints.Count == 0)
        {
            return new WebhookDispatchResult(eventId, MatchedEndpoints: 0, DeliveryIds: []);
        }

        List<Guid> deliveryIds = new(endpoints.Count);
        foreach (WebhookEndpointRecord endpoint in endpoints)
        {
            Guid deliveryId = Guid.CreateVersion7();
            _ = await _store.CreateDeliveryAsync(
                new WebhookDeliveryWorkItem(deliveryId, endpoint.Id, eventType, _options.MaxAttempts),
                cancellationToken);

            string jobDedupKey = string.IsNullOrWhiteSpace(dedupKey)
                ? $"webhook:{deliveryId:N}:attempt:1"
                : $"webhook:{eventType}:{endpoint.Id:N}:{dedupKey}";

            _ = await _queue.DispatchAsync(
                new WebhookDeliveryJob(deliveryId, endpoint.Id, eventType, payloadJson, Attempt: 1, _options.MaxAttempts),
                new KernDispatchOptions
                {
                    Queue = _options.Queue,
                    DeduplicationKey = jobDedupKey,
                },
                cancellationToken);

            deliveryIds.Add(deliveryId);
        }

        return new WebhookDispatchResult(eventId, endpoints.Count, deliveryIds);
    }
}
