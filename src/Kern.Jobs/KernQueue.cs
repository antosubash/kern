using System.Diagnostics;
using System.Text.Json;
using Kern.Core.Diagnostics;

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
        (string queue, TimeSpan delay, string? explicitDedupKey, KernUniqueBehavior behavior, bool replaceExisting) =
            ResolveAndValidate(registration, options);

        string payloadJson = JsonSerializer.Serialize(job, KernJobRegistry.SerializerOptions);
        string? effectiveDedupKey = ResolveDeduplicationKey(registration, job, payloadJson, explicitDedupKey);

        QueueEnqueueItem item = new(
            queue,
            registration.Name,
            payloadJson,
            registration.Options.MaxAttempts,
            delay,
            effectiveDedupKey,
            replaceExisting);

        QueueEnqueueResult result = await _driver.PushAsync(item, cancellationToken);
        if (result.Enqueued || effectiveDedupKey is null)
        {
            return result;
        }

        string outcome = behavior == KernUniqueBehavior.Merge ? "merged" : "rejected";
        RecordDeduplication(registration.Name, queue, outcome, effectiveDedupKey);

        if (behavior == KernUniqueBehavior.Merge)
        {
            long? existingId = await _driver.FindByDeduplicationKeyAsync(queue, effectiveDedupKey, cancellationToken);
            return new QueueEnqueueResult(false, existingId);
        }

        return result;
    }

    public async Task<int> DispatchBulkAsync<TJob>(
        IEnumerable<TJob> jobs,
        KernDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(jobs);

        KernJobRegistration registration = _registry.GetRequired(typeof(TJob));
        (string queue, TimeSpan delay, string? explicitDedupKey, KernUniqueBehavior behavior, bool replaceExisting) =
            ResolveAndValidate(registration, options);

        List<QueueEnqueueItem> items = [];
        foreach (TJob job in jobs)
        {
            ArgumentNullException.ThrowIfNull(job);

            string payloadJson = JsonSerializer.Serialize(job, KernJobRegistry.SerializerOptions);
            string? effectiveDedupKey = ResolveDeduplicationKey(registration, job, payloadJson, explicitDedupKey);

            items.Add(new QueueEnqueueItem(
                queue,
                registration.Name,
                payloadJson,
                registration.Options.MaxAttempts,
                delay,
                effectiveDedupKey,
                replaceExisting));
        }

        if (items.Count == 0)
        {
            return 0;
        }

        int enqueued = await _driver.PushBulkAsync(items, cancellationToken);
        int skipped = items.Count - enqueued;
        if (skipped > 0)
        {
            string outcome = behavior == KernUniqueBehavior.Merge ? "merged" : "rejected";
            TagList tags = new()
            {
                { "kern.job.type", registration.Name },
                { "kern.job.queue", queue },
                { "kern.job.dedup_outcome", outcome },
            };
            KernDiagnostics.JobsDeduplicated.Add(skipped, tags);
        }

        return enqueued;
    }

    private (string Queue, TimeSpan Delay, string? DeduplicationKey, KernUniqueBehavior Behavior, bool ReplaceExisting) ResolveAndValidate(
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
        if (deduplicationKey is not null)
        {
            KernJobsValidator.ValidateKey(deduplicationKey, nameof(KernDispatchOptions.DeduplicationKey));
        }

        bool hasDebounceKey = options?.DebounceKey is not null;
        bool hasDebounceWindow = options?.DebounceWindow is not null;
        bool replaceExisting = false;

        if (hasDebounceKey != hasDebounceWindow)
        {
            throw new ArgumentException(
                "DebounceKey and DebounceWindow must both be specified when debouncing a job.",
                nameof(options));
        }

        if (hasDebounceKey && hasDebounceWindow)
        {
            KernJobsValidator.ValidateKey(options!.DebounceKey, nameof(KernDispatchOptions.DebounceKey));

            TimeSpan debounceWindow = options.DebounceWindow!.Value;
            if (debounceWindow <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "DebounceWindow must be greater than zero.");
            }

            if (deduplicationKey is not null)
            {
                throw new ArgumentException(
                    "DeduplicationKey and DebounceKey cannot both be specified.",
                    nameof(options));
            }

            if (options.Delay is not null)
            {
                throw new ArgumentException(
                    "Delay and DebounceWindow cannot both be specified.",
                    nameof(options));
            }

            deduplicationKey = $"kern:debounce:{KernJobRedactor.ComputeKeyHash($"{registration.Name}\0{options.DebounceKey}")}";
            delay = debounceWindow;
            replaceExisting = true;
        }

        KernUniqueBehavior behavior = options?.UniqueBehavior ?? registration.Options.UniqueBehavior;
        if (!Enum.IsDefined(behavior))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"UniqueBehavior value '{behavior}' is not supported.");
        }

        return (queue, delay, deduplicationKey, behavior, replaceExisting);
    }

    private static string? ResolveDeduplicationKey<TJob>(
        KernJobRegistration registration,
        TJob job,
        string payloadJson,
        string? explicitDedupKey)
        where TJob : IKernJob
    {
        if (explicitDedupKey is not null)
        {
            return explicitDedupKey;
        }

        if (registration.Options.UniqueKeySelector is not null)
        {
            string rawKey = registration.Options.UniqueKeySelector(job);
            KernJobsValidator.ValidateKey(rawKey, "UniqueKey");
            return $"kern:uniq:{KernJobRedactor.ComputeKeyHash($"{registration.Name}\0{rawKey}")}";
        }

        if (registration.Options.Unique)
        {
            return $"kern:uniq:{KernJobRedactor.ComputeKeyHash($"{registration.Name}\0{payloadJson}")}";
        }

        return null;
    }

    private static void RecordDeduplication(string jobType, string queue, string outcome, string dedupKey)
    {
        TagList tags = new()
        {
            { "kern.job.type", jobType },
            { "kern.job.queue", queue },
            { "kern.job.dedup_outcome", outcome },
            { "kern.job.dedup_hash", KernJobRedactor.ComputeTelemetryHash(dedupKey) },
        };
        KernDiagnostics.JobsDeduplicated.Add(1, tags);
    }
}
