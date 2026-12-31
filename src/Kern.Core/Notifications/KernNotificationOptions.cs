namespace Kern.Core.Notifications;

/// <summary>
/// Shared configuration limits and defaults for Kern notifications.
/// </summary>
public sealed class KernNotificationOptions
{
    public IReadOnlyList<string> DefaultChannels { get; set; } = [KernNotificationDefaults.DatabaseChannel];

    /// <summary>
    /// Queue name used when <c>Kern.Jobs</c> dispatches notification channels asynchronously.
    /// </summary>
    public string QueueName { get; set; } = KernNotificationDefaults.DefaultQueueName;

    public int MaxAttempts { get; set; } = 5;

    public int MaxRecipientIdLength { get; set; } = 200;

    public int MaxTypeLength { get; set; } = 128;

    public int MaxTitleLength { get; set; } = 200;

    public int MaxBodyLength { get; set; } = 4000;

    public int MaxHrefLength { get; set; } = 512;

    public int MaxDataBytes { get; set; } = 8192;

    public int MaxChannelsPerNotification { get; set; } = 10;

    public int DefaultPageSize { get; set; } = 20;

    public int MaxPageSize { get; set; } = 100;

    /// <summary>
    /// When <see langword="true"/> and <see cref="INotificationDispatcher"/> is registered (via <c>Kern.Jobs</c>),
    /// <see cref="IKernNotifier.SendAsync(NotificationRecipient, INotification, KernNotificationDispatchOptions?, CancellationToken)"/>
    /// enqueues durable per-channel jobs.
    /// </summary>
    public bool UseJobsQueue { get; set; } = true;
}
