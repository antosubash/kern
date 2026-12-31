using System.Data.Common;
using System.Text.Json;
using Kern.Data.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kern.Realtime.Outbox;

public static class KernOutboxRealtimeExtensions
{
    public static Task<OutboxEnqueueResult> BroadcastAsync(
        this IKernOutbox outbox,
        string channel,
        string eventName,
        object? payload = null,
        DbTransaction? transaction = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outbox);

        if (!KernRealtimeValidator.IsValidChannelName(channel))
        {
            throw new ArgumentException($"Invalid realtime channel name '{channel}'.", nameof(channel));
        }

        if (!KernRealtimeValidator.IsValidEventName(eventName))
        {
            throw new ArgumentException($"Invalid realtime event name '{eventName}'.", nameof(eventName));
        }

        JsonElement? payloadElement = payload is null
            ? null
            : JsonSerializer.SerializeToElement(payload, RealtimeOutboxHandler.SerializerOptions);

        RealtimeOutboxPayload envelope = new(channel, eventName, payloadElement);
        string envelopeJson = JsonSerializer.Serialize(envelope, RealtimeOutboxHandler.SerializerOptions);

        return outbox.EnqueueAsync(
            RealtimeOutboxHandler.OutboxKind,
            envelopeJson,
            transaction,
            dedupKey,
            cancellationToken: cancellationToken);
    }

    public static Task<OutboxEnqueueResult> BroadcastAsync(
        this IKernOutbox outbox,
        string channel,
        string eventName,
        DbContext dbContext,
        object? payload = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        DbTransaction? transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
        return outbox.BroadcastAsync(channel, eventName, payload, transaction, dedupKey, cancellationToken);
    }

    public static Task<OutboxEnqueueResult> InvalidateAsync(
        this IKernOutbox outbox,
        string channel,
        DbTransaction? transaction = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default) =>
        outbox.BroadcastAsync(channel, "invalidate", payload: null, transaction, dedupKey, cancellationToken);

    public static Task<OutboxEnqueueResult> InvalidateAsync(
        this IKernOutbox outbox,
        string channel,
        DbContext dbContext,
        string? dedupKey = null,
        CancellationToken cancellationToken = default) =>
        outbox.BroadcastAsync(channel, "invalidate", dbContext, payload: null, dedupKey, cancellationToken);
}
