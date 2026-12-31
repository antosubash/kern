using System.Data.Common;
using System.Text.Json;
using Kern.Core.Webhooks;
using Kern.Data.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kern.Jobs.Webhooks;

/// <summary>
/// Transactional outbox helpers for staging outgoing webhooks atomically alongside database writes.
/// </summary>
public static class KernOutboxWebhookExtensions
{
    public static Task<OutboxEnqueueResult> DispatchWebhookAsync(
        this IKernOutbox outbox,
        string eventType,
        string payloadJson,
        DbTransaction? transaction = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outbox);

        if (!WebhookValidation.TryValidateEventType(eventType, allowWildcard: false, out string? eventError))
        {
            throw new ArgumentException(eventError, nameof(eventType));
        }

        if (!WebhookValidation.TryValidatePayloadJson(payloadJson, WebhookDefaults.AbsoluteMaxPayloadBytes, out string? payloadError))
        {
            throw new ArgumentException(payloadError, nameof(payloadJson));
        }

        WebhookOutboxPayload envelope = new(eventType, payloadJson, dedupKey);
        string envelopeJson = JsonSerializer.Serialize(envelope, WebhookOutboxHandler.SerializerOptions);
        return outbox.EnqueueAsync(
            WebhookOutboxHandler.OutboxKind,
            envelopeJson,
            transaction,
            dedupKey,
            cancellationToken: cancellationToken);
    }

    public static Task<OutboxEnqueueResult> DispatchWebhookAsync(
        this IKernOutbox outbox,
        string eventType,
        string payloadJson,
        DbContext dbContext,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        DbTransaction? transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
        return outbox.DispatchWebhookAsync(eventType, payloadJson, transaction, dedupKey, cancellationToken);
    }
}
