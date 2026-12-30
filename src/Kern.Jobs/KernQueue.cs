using System.Text.Json;

namespace Kern.Jobs;

#pragma warning disable CA1711 // Domain name for durable job queue dispatcher, not a collection type.
public sealed class KernQueue : IKernQueue
#pragma warning restore CA1711
{
    private readonly IQueueDriver _driver;
    private readonly KernJobRegistry _registry;
    private readonly KernJobsOptions _options;

    public KernQueue(IQueueDriver driver, KernJobRegistry registry, KernJobsOptions options)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);

        _driver = driver;
        _registry = registry;
        _options = options;
    }

    public async Task<QueueEnqueueResult> DispatchAsync<TJob>(
        TJob job,
        KernDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(job);

        KernJobRegistration registration = _registry.GetRequired(typeof(TJob));
        (string queue, TimeSpan delay, string? deduplicationKey) = ResolveAndValidate(registration, options);

        string payloadJson = JsonSerializer.Serialize(job, KernJobRegistry.SerializerOptions);
        QueueEnqueueItem item = new(
            queue,
            registration.Name,
            payloadJson,
            registration.Options.MaxAttempts,
            delay,
            deduplicationKey);

        return await _driver.PushAsync(item, cancellationToken);
    }

    public async Task<int> DispatchBulkAsync<TJob>(
        IEnumerable<TJob> jobs,
        KernDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(jobs);

        KernJobRegistration registration = _registry.GetRequired(typeof(TJob));
        (string queue, TimeSpan delay, string? deduplicationKey) = ResolveAndValidate(registration, options);

        List<QueueEnqueueItem> items = [];
        foreach (TJob job in jobs)
        {
            ArgumentNullException.ThrowIfNull(job);

            string payloadJson = JsonSerializer.Serialize(job, KernJobRegistry.SerializerOptions);
            items.Add(new QueueEnqueueItem(
                queue,
                registration.Name,
                payloadJson,
                registration.Options.MaxAttempts,
                delay,
                deduplicationKey));
        }

        if (items.Count == 0)
        {
            return 0;
        }

        return await _driver.PushBulkAsync(items, cancellationToken);
    }

    private (string Queue, TimeSpan Delay, string? DeduplicationKey) ResolveAndValidate(
        KernJobRegistration registration,
        KernDispatchOptions? options)
    {
        string queue = options?.Queue ?? registration.Options.Queue ?? _options.DefaultQueue;
        if (!KernJobsValidator.IsValidQueueName(queue))
        {
            throw new ArgumentException(
                $"Queue name '{queue}' must match '^[a-z][a-z0-9:._-]*$'.",
                nameof(options));
        }

        TimeSpan delay = options?.Delay ?? TimeSpan.Zero;
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Dispatch delay must not be negative.");
        }

        string? deduplicationKey = options?.DeduplicationKey;
        if (deduplicationKey is not null && string.IsNullOrWhiteSpace(deduplicationKey))
        {
            throw new ArgumentException(
                "DeduplicationKey must not be empty or whitespace when specified.",
                nameof(options));
        }

        return (queue, delay, deduplicationKey);
    }
}
