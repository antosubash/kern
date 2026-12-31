namespace Kern.Core.Webhooks;

/// <summary>
/// Backing storage contract for outgoing webhook endpoints (with encrypted signing secrets)
/// and redacted delivery attempt records (Rule 14).
/// </summary>
public interface IWebhookStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<WebhookEndpointRecord> CreateEndpointAsync(
        WebhookEndpointRegistration registration,
        CancellationToken cancellationToken = default);

    Task<WebhookEndpointRecord?> GetEndpointAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the endpoint alongside its decrypted signing secret strictly for outgoing delivery signing.
    /// </summary>
    Task<WebhookEndpointWithSecret?> GetEndpointWithSecretAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WebhookEndpointRecord>> ListEndpointsAsync(
        bool includeDisabled = true,
        int limit = 100,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WebhookEndpointRecord>> ListSubscribedEndpointsAsync(
        string eventType,
        CancellationToken cancellationToken = default);

    Task<bool> SetEndpointEnabledAsync(
        Guid endpointId,
        bool enabled,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteEndpointAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default);

    Task<WebhookDeliveryRecord> CreateDeliveryAsync(
        WebhookDeliveryWorkItem item,
        CancellationToken cancellationToken = default);

    Task<WebhookDeliveryRecord?> GetDeliveryAsync(
        Guid deliveryId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WebhookDeliveryRecord>> ListDeliveriesAsync(
        Guid? endpointId = null,
        int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically updates the delivery record and its parent endpoint's consecutive-failure counter,
    /// resetting on success or auto-disabling the endpoint when <paramref name="autoDisableThreshold"/> is reached.
    /// </summary>
    Task<WebhookDeliveryRecord?> RecordAttemptAsync(
        Guid deliveryId,
        WebhookDeliveryAttemptResult attempt,
        DateTimeOffset? nextAttemptAt,
        bool markTerminalFailure,
        int autoDisableThreshold,
        CancellationToken cancellationToken = default);
}
