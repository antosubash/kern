namespace Kern.Core.Notifications;

/// <summary>
/// Application-facing multi-channel notification sender honoring recipient channel preferences
/// and refusing unknown channels or invalid inputs loudly (Rule 11).
/// </summary>
public interface IKernNotifier
{
    Task<NotificationDispatchResult> SendAsync(
        NotificationRecipient recipient,
        INotification notification,
        KernNotificationDispatchOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<NotificationDispatchResult> SendAsync(
        NotificationEnvelope envelope,
        IReadOnlyList<string>? channels = null,
        KernNotificationDispatchOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<NotificationDispatchResult> SendNowAsync(
        NotificationRecipient recipient,
        INotification notification,
        CancellationToken cancellationToken = default);

    Task<NotificationDispatchResult> SendNowAsync(
        NotificationEnvelope envelope,
        IReadOnlyList<string>? channels = null,
        CancellationToken cancellationToken = default);
}
