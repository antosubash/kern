using Kern.Core.Notifications;

namespace Kern.Jobs.Notifications;

/// <summary>
/// Dispatches each enabled notification channel as an independent durable <see cref="SendNotificationJob"/>
/// so retries on one channel never duplicate deliveries on another.
/// </summary>
public sealed class QueueNotificationDispatcher : INotificationDispatcher
{
    private readonly IKernQueue _queue;
    private readonly IQueueDriver _driver;
    private readonly KernJobsOptions _jobsOptions;

    public QueueNotificationDispatcher(IKernQueue queue, IQueueDriver driver, KernJobsOptions jobsOptions)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(jobsOptions);

        _queue = queue;
        _driver = driver;
        _jobsOptions = jobsOptions;
    }

    public async Task<IReadOnlyList<NotificationChannelResult>> DispatchAsync(
        NotificationEnvelope envelope,
        IReadOnlyList<string> channels,
        KernNotificationDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(channels);

        await _driver.EnsureSchemaAsync(cancellationToken);

        string queueName = string.IsNullOrWhiteSpace(options?.Queue)
            ? _jobsOptions.DefaultQueue
            : options.Queue;

        List<NotificationChannelResult> results = new(channels.Count);
        for (int index = 0; index < channels.Count; index++)
        {
            string channelName = channels[index];
            string? dedupKey = string.IsNullOrWhiteSpace(options?.DeduplicationKey)
                ? null
                : $"{options.DeduplicationKey}:{channelName}";

            KernDispatchOptions dispatchOptions = new()
            {
                Queue = queueName,
                Delay = options?.Delay,
                DeduplicationKey = dedupKey,
            };

            QueueEnqueueResult enqueued = await _queue.DispatchAsync(
                new SendNotificationJob(envelope, channelName),
                dispatchOptions,
                cancellationToken);

            results.Add(new NotificationChannelResult(
                channelName,
                NotificationDeliveryStatus.Queued,
                enqueued.JobId));
        }

        return results;
    }
}
