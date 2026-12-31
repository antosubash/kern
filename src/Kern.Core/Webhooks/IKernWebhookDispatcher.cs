namespace Kern.Core.Webhooks;

/// <summary>
/// Application-facing outgoing webhook dispatcher that fans out signed events to subscribed endpoints
/// over durable background jobs (or the transactional outbox).
/// </summary>
public interface IKernWebhookDispatcher
{
    Task<WebhookDispatchResult> DispatchAsync(
        string eventType,
        object payload,
        string? dedupKey = null,
        CancellationToken cancellationToken = default);

    Task<WebhookDispatchResult> DispatchJsonAsync(
        string eventType,
        string payloadJson,
        string? dedupKey = null,
        CancellationToken cancellationToken = default);
}
