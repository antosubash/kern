namespace Kern.Core.Notifications;

/// <summary>
/// Optional background dispatcher (implemented by <c>Kern.Jobs</c>) that enqueues validated notification
/// deliveries onto a durable queue so transient channel failures retry independently across nodes.
/// </summary>
public interface INotificationDispatcher
{
    Task<IReadOnlyList<NotificationChannelResult>> DispatchAsync(
        NotificationEnvelope envelope,
        IReadOnlyList<string> channels,
        KernNotificationDispatchOptions? options = null,
        CancellationToken cancellationToken = default);
}
