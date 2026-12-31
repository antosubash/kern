namespace Kern.Core.Notifications;

/// <summary>
/// Pluggable delivery channel for Kern notifications (for example, <c>database</c>, <c>mail</c>, or <c>realtime</c>).
/// Implementations must be safe to retry because queued and outbox deliveries are at-least-once.
/// </summary>
public interface INotificationChannel
{
    string Name { get; }

    Task SendAsync(NotificationEnvelope envelope, CancellationToken cancellationToken = default);
}
