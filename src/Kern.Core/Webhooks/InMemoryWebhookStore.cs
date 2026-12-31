using Microsoft.AspNetCore.DataProtection;

namespace Kern.Core.Webhooks;

/// <summary>
/// Thread-safe in-memory <see cref="IWebhookStore"/> fake and zero-config local driver.
/// Mirrors <c>PostgresWebhookStore</c> validation, secret protection, and atomic failure/auto-disable semantics.
/// </summary>
public sealed class InMemoryWebhookStore : IWebhookStore
{
    private const string _autoDisableReason = "auto_disabled_max_failures";

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, EndpointEntry> _endpoints = [];
    private readonly Dictionary<Guid, WebhookDeliveryRecord> _deliveries = [];
    private readonly TimeProvider _timeProvider;
    private readonly IDataProtector? _secretProtector;
    private readonly bool _allowInsecureHttp;

    public InMemoryWebhookStore(
        TimeProvider timeProvider,
        IDataProtectionProvider? dataProtectionProvider = null,
        bool allowInsecureHttp = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _secretProtector = dataProtectionProvider?.CreateProtector(WebhookDefaults.DataProtectionPurpose);
        _allowInsecureHttp = allowInsecureHttp;
    }

    public string DriverName => "memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<WebhookEndpointRecord> CreateEndpointAsync(
        WebhookEndpointRegistration registration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(registration);

        if (!WebhookValidation.TryValidateEndpointUrl(registration.Url, _allowInsecureHttp, out _, out string? urlError))
        {
            throw new ArgumentException(urlError, nameof(registration));
        }

        if (!WebhookValidation.TryValidateSecret(registration.Secret, out string? secretError))
        {
            throw new ArgumentException(secretError, nameof(registration));
        }

        if (!WebhookValidation.TryValidateEventTypes(registration.EventTypes, out IReadOnlyList<string> eventTypes, out string? eventError))
        {
            throw new ArgumentException(eventError, nameof(registration));
        }

        Guid id = registration.Id is { } explicitId && explicitId != Guid.Empty
            ? explicitId
            : Guid.CreateVersion7();
        DateTimeOffset now = _timeProvider.GetUtcNow();
        string storedSecret = _secretProtector is not null
            ? _secretProtector.Protect(registration.Secret)
            : registration.Secret;

        WebhookEndpointRecord record = new(
            id,
            registration.Url,
            eventTypes,
            registration.Enabled,
            ConsecutiveFailures: 0,
            DisabledAt: registration.Enabled ? null : now,
            DisabledReason: registration.Enabled ? null : "disabled_on_create",
            CreatedAt: now,
            UpdatedAt: now);

        lock (_gate)
        {
            if (!_endpoints.TryAdd(id, new EndpointEntry(record, storedSecret)))
            {
                throw new InvalidOperationException($"Webhook endpoint '{id:D}' already exists.");
            }
        }

        return Task.FromResult(CloneEndpoint(record));
    }

    public Task<WebhookEndpointRecord?> GetEndpointAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (endpointId == Guid.Empty)
        {
            return Task.FromResult<WebhookEndpointRecord?>(null);
        }

        lock (_gate)
        {
            return Task.FromResult(_endpoints.TryGetValue(endpointId, out EndpointEntry? entry)
                ? CloneEndpoint(entry.Record)
                : null);
        }
    }

    public Task<WebhookEndpointWithSecret?> GetEndpointWithSecretAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (endpointId == Guid.Empty)
        {
            return Task.FromResult<WebhookEndpointWithSecret?>(null);
        }

        lock (_gate)
        {
            if (!_endpoints.TryGetValue(endpointId, out EndpointEntry? entry))
            {
                return Task.FromResult<WebhookEndpointWithSecret?>(null);
            }

            string secret = _secretProtector is not null
                ? _secretProtector.Unprotect(entry.StoredSecret)
                : entry.StoredSecret;

            return Task.FromResult<WebhookEndpointWithSecret?>(
                new WebhookEndpointWithSecret(CloneEndpoint(entry.Record), secret));
        }
    }

    public Task<IReadOnlyList<WebhookEndpointRecord>> ListEndpointsAsync(
        bool includeDisabled = true,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        }

        int cappedLimit = Math.Min(limit, 500);
        lock (_gate)
        {
            IReadOnlyList<WebhookEndpointRecord> results = _endpoints.Values
                .Where(entry => includeDisabled || entry.Record.Enabled)
                .OrderByDescending(static entry => entry.Record.CreatedAt)
                .ThenByDescending(static entry => entry.Record.Id)
                .Take(cappedLimit)
                .Select(static entry => CloneEndpoint(entry.Record))
                .ToArray();

            return Task.FromResult(results);
        }
    }

    public Task<IReadOnlyList<WebhookEndpointRecord>> ListSubscribedEndpointsAsync(
        string eventType,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!WebhookValidation.TryValidateEventType(eventType, allowWildcard: false, out string? error))
        {
            throw new ArgumentException(error, nameof(eventType));
        }

        lock (_gate)
        {
            IReadOnlyList<WebhookEndpointRecord> results = _endpoints.Values
                .Where(entry => entry.Record.Enabled && WebhookValidation.EndpointMatchesEvent(entry.Record.EventTypes, eventType))
                .OrderBy(static entry => entry.Record.CreatedAt)
                .ThenBy(static entry => entry.Record.Id)
                .Select(static entry => CloneEndpoint(entry.Record))
                .ToArray();

            return Task.FromResult(results);
        }
    }

    public Task<bool> SetEndpointEnabledAsync(
        Guid endpointId,
        bool enabled,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (endpointId == Guid.Empty)
        {
            return Task.FromResult(false);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        string? sanitizedReason = enabled ? null : WebhookValidation.SanitizeErrorType(reason) ?? "disabled_manually";

        lock (_gate)
        {
            if (!_endpoints.TryGetValue(endpointId, out EndpointEntry? entry))
            {
                return Task.FromResult(false);
            }

            WebhookEndpointRecord updated = entry.Record with
            {
                Enabled = enabled,
                ConsecutiveFailures = enabled ? 0 : entry.Record.ConsecutiveFailures,
                DisabledAt = enabled ? null : (entry.Record.DisabledAt ?? now),
                DisabledReason = sanitizedReason,
                UpdatedAt = now,
            };

            _endpoints[endpointId] = entry with { Record = updated };
            return Task.FromResult(true);
        }
    }

    public Task<bool> DeleteEndpointAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (endpointId == Guid.Empty)
        {
            return Task.FromResult(false);
        }

        lock (_gate)
        {
            if (!_endpoints.Remove(endpointId))
            {
                return Task.FromResult(false);
            }

            Guid[] deliveryIds = _deliveries.Values
                .Where(d => d.EndpointId == endpointId)
                .Select(static d => d.Id)
                .ToArray();
            foreach (Guid deliveryId in deliveryIds)
            {
                _ = _deliveries.Remove(deliveryId);
            }

            return Task.FromResult(true);
        }
    }

    public Task<WebhookDeliveryRecord> CreateDeliveryAsync(
        WebhookDeliveryWorkItem item,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(item);

        if (item.DeliveryId == Guid.Empty)
        {
            throw new ArgumentException("DeliveryId must not be empty.", nameof(item));
        }

        if (item.EndpointId == Guid.Empty)
        {
            throw new ArgumentException("EndpointId must not be empty.", nameof(item));
        }

        if (!WebhookValidation.TryValidateEventType(item.EventType, allowWildcard: false, out string? eventError))
        {
            throw new ArgumentException(eventError, nameof(item));
        }

        if (item.MaxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(item), "MaxAttempts must be at least 1.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_endpoints.ContainsKey(item.EndpointId))
            {
                throw new InvalidOperationException($"Webhook endpoint '{item.EndpointId:D}' does not exist.");
            }

            WebhookDeliveryRecord record = new(
                item.DeliveryId,
                item.EndpointId,
                item.EventType,
                WebhookDeliveryStatus.Pending,
                Attempts: 0,
                MaxAttempts: item.MaxAttempts,
                LastStatusCode: null,
                LastLatencyMs: null,
                LastErrorType: null,
                NextAttemptAt: now,
                DeliveredAt: null,
                CreatedAt: now,
                UpdatedAt: now);

            if (!_deliveries.TryAdd(item.DeliveryId, record))
            {
                throw new InvalidOperationException($"Webhook delivery '{item.DeliveryId:D}' already exists.");
            }

            return Task.FromResult(record);
        }
    }

    public Task<WebhookDeliveryRecord?> GetDeliveryAsync(
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (deliveryId == Guid.Empty)
        {
            return Task.FromResult<WebhookDeliveryRecord?>(null);
        }

        lock (_gate)
        {
            return Task.FromResult(_deliveries.GetValueOrDefault(deliveryId));
        }
    }

    public Task<IReadOnlyList<WebhookDeliveryRecord>> ListDeliveriesAsync(
        Guid? endpointId = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        }

        int cappedLimit = Math.Min(limit, 500);
        lock (_gate)
        {
            IReadOnlyList<WebhookDeliveryRecord> results = _deliveries.Values
                .Where(d => !endpointId.HasValue || d.EndpointId == endpointId.Value)
                .OrderByDescending(static d => d.CreatedAt)
                .ThenByDescending(static d => d.Id)
                .Take(cappedLimit)
                .ToArray();

            return Task.FromResult(results);
        }
    }

    public Task<WebhookDeliveryRecord?> RecordAttemptAsync(
        Guid deliveryId,
        WebhookDeliveryAttemptResult attempt,
        DateTimeOffset? nextAttemptAt,
        bool markTerminalFailure,
        int autoDisableThreshold,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(attempt);

        if (autoDisableThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(autoDisableThreshold), "AutoDisableThreshold must be at least 1.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        string? sanitizedError = attempt.Succeeded ? null : WebhookValidation.SanitizeErrorType(attempt.ErrorType);
        double latencyMs = attempt.LatencyMs < 0 || double.IsNaN(attempt.LatencyMs) || double.IsInfinity(attempt.LatencyMs)
            ? 0
            : attempt.LatencyMs;

        lock (_gate)
        {
            if (!_deliveries.TryGetValue(deliveryId, out WebhookDeliveryRecord? existing) ||
                !_endpoints.TryGetValue(existing.EndpointId, out EndpointEntry? endpointEntry))
            {
                return Task.FromResult<WebhookDeliveryRecord?>(null);
            }

            WebhookDeliveryStatus newStatus;
            DateTimeOffset? deliveredAt = existing.DeliveredAt;
            DateTimeOffset? updatedNextAttemptAt;

            if (attempt.Succeeded)
            {
                newStatus = WebhookDeliveryStatus.Delivered;
                deliveredAt = now;
                updatedNextAttemptAt = null;

                WebhookEndpointRecord resetEndpoint = endpointEntry.Record with
                {
                    ConsecutiveFailures = 0,
                    UpdatedAt = now,
                };
                _endpoints[existing.EndpointId] = endpointEntry with { Record = resetEndpoint };
            }
            else
            {
                int newFailures = endpointEntry.Record.ConsecutiveFailures + 1;
                bool shouldDisable = attempt.DisableEndpointImmediately || newFailures >= autoDisableThreshold;
                bool endpointDisabled = !endpointEntry.Record.Enabled || shouldDisable;

                if (shouldDisable && endpointEntry.Record.Enabled)
                {
                    string reason = attempt.DisableEndpointImmediately
                        ? (sanitizedError ?? "auto_disabled")
                        : _autoDisableReason;
                    WebhookEndpointRecord disabledEndpoint = endpointEntry.Record with
                    {
                        Enabled = false,
                        ConsecutiveFailures = newFailures,
                        DisabledAt = now,
                        DisabledReason = reason,
                        UpdatedAt = now,
                    };
                    _endpoints[existing.EndpointId] = endpointEntry with { Record = disabledEndpoint };
                }
                else
                {
                    WebhookEndpointRecord failedEndpoint = endpointEntry.Record with
                    {
                        ConsecutiveFailures = newFailures,
                        UpdatedAt = now,
                    };
                    _endpoints[existing.EndpointId] = endpointEntry with { Record = failedEndpoint };
                }

                if (endpointDisabled)
                {
                    newStatus = WebhookDeliveryStatus.Disabled;
                    updatedNextAttemptAt = null;
                }
                else if (markTerminalFailure)
                {
                    newStatus = WebhookDeliveryStatus.Failed;
                    updatedNextAttemptAt = null;
                }
                else
                {
                    newStatus = WebhookDeliveryStatus.Retrying;
                    updatedNextAttemptAt = nextAttemptAt;
                }
            }

            WebhookDeliveryRecord updated = existing with
            {
                Status = newStatus,
                Attempts = existing.Attempts + 1,
                LastStatusCode = attempt.StatusCode,
                LastLatencyMs = latencyMs,
                LastErrorType = sanitizedError,
                NextAttemptAt = updatedNextAttemptAt,
                DeliveredAt = deliveredAt,
                UpdatedAt = now,
            };

            _deliveries[deliveryId] = updated;
            return Task.FromResult<WebhookDeliveryRecord?>(updated);
        }
    }

    private static WebhookEndpointRecord CloneEndpoint(WebhookEndpointRecord record) =>
        record with { EventTypes = [.. record.EventTypes] };

    private sealed record EndpointEntry(WebhookEndpointRecord Record, string StoredSecret);
}
