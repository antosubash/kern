using System.Data.Common;
using System.Text.Json;
using Kern.Core.Notifications;
using Kern.Data.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kern.Data.Notifications.Outbox;

public static class KernOutboxNotificationExtensions
{
    public static Task<OutboxEnqueueResult> NotifyAsync(
        this IKernOutbox outbox,
        NotificationRecipient recipient,
        INotification notification,
        KernNotificationOptions notificationOptions,
        TimeProvider timeProvider,
        DbTransaction? transaction = null,
        KernNotificationDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(notificationOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);

        NotificationEnvelope envelope = new(
            Guid.CreateVersion7(),
            recipient,
            notification.Type,
            notification.Title,
            notification.Body,
            notification.Href,
            notification.Data,
            timeProvider.GetUtcNow().ToUniversalTime());

        return outbox.NotifyAsync(
            envelope,
            notification.Channels,
            notificationOptions,
            timeProvider,
            transaction,
            dispatchOptions,
            dedupKey,
            cancellationToken);
    }

    public static Task<OutboxEnqueueResult> NotifyAsync(
        this IKernOutbox outbox,
        NotificationEnvelope envelope,
        IReadOnlyList<string>? channels,
        KernNotificationOptions notificationOptions,
        TimeProvider timeProvider,
        DbTransaction? transaction = null,
        KernNotificationDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(notificationOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);

        NotificationEnvelope normalized = KernNotificationValidation.ValidateAndNormalizeEnvelope(
            envelope,
            notificationOptions,
            timeProvider);
        IReadOnlyList<string> resolvedChannels = KernNotificationValidation.ValidateAndResolveChannels(
            channels,
            notificationOptions);

        if (resolvedChannels.Contains(KernNotificationDefaults.MailChannel, StringComparer.Ordinal) &&
            string.IsNullOrWhiteSpace(normalized.Recipient.Email))
        {
            throw new ArgumentException(
                "Notification recipient must include an email address when staging for the 'mail' channel.",
                nameof(envelope));
        }

        if (dispatchOptions?.Delay is { } delay && delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(dispatchOptions), "Dispatch delay must not be negative.");
        }

        NotificationOutboxPayload payload = new(
            normalized,
            resolvedChannels,
            string.IsNullOrWhiteSpace(dispatchOptions?.Queue) ? notificationOptions.QueueName : dispatchOptions.Queue,
            dispatchOptions?.Delay,
            dispatchOptions?.DeduplicationKey);

        string json = JsonSerializer.Serialize(payload, NotificationOutboxHandler.SerializerOptions);
        return outbox.EnqueueAsync(
            NotificationOutboxHandler.OutboxKind,
            json,
            transaction,
            dedupKey,
            cancellationToken: cancellationToken);
    }

    public static Task<OutboxEnqueueResult> NotifyAsync(
        this IKernOutbox outbox,
        NotificationRecipient recipient,
        INotification notification,
        KernNotificationOptions notificationOptions,
        TimeProvider timeProvider,
        DbContext dbContext,
        KernNotificationDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        DbTransaction? transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
        return outbox.NotifyAsync(
            recipient,
            notification,
            notificationOptions,
            timeProvider,
            transaction,
            dispatchOptions,
            dedupKey,
            cancellationToken);
    }
}
