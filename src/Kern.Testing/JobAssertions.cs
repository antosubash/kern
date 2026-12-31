using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Jobs;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Testing;

/// <summary>
/// Scoped assertions and deterministic runner for jobs queued through a <see cref="KernTestApp{TEntryPoint}"/> instance.
/// </summary>
public sealed class KernJobAssertions
{
    private const int _maxDrainIterations = 1000;

    private static readonly JsonSerializerOptions _jobJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly FakeJobState _state;
    private readonly Func<IServiceProvider> _servicesAccessor;

    internal KernJobAssertions(FakeJobState state, Func<IServiceProvider> servicesAccessor)
    {
        _state = state;
        _servicesAccessor = servicesAccessor;
    }

    public IReadOnlyList<QueueEnqueueItem> QueuedItems => _state.GetItems();

    public TJob AssertQueued<TJob>(Func<TJob, bool>? predicate = null)
        where TJob : IKernJob
    {
        IServiceProvider services = _servicesAccessor();
        KernJobRegistry registry = services.GetService<KernJobRegistry>()
            ?? throw new InvalidOperationException("Kern.Jobs is not registered in this application.");

        KernJobRegistration registration = registry.GetRequired(typeof(TJob));
        IReadOnlyList<QueueEnqueueItem> snapshot = _state.GetItems();

        foreach (QueueEnqueueItem item in snapshot)
        {
            if (!string.Equals(item.JobType, registration.Name, StringComparison.Ordinal))
            {
                continue;
            }

            TJob? deserialized = JsonSerializer.Deserialize<TJob>(item.PayloadJson, _jobJsonOptions);
            if (deserialized is not null && (predicate is null || predicate(deserialized)))
            {
                return deserialized;
            }
        }

        throw new KernAssertionException(
            $"Expected job '{typeof(TJob).Name}' to be queued, but no matching job was found ({snapshot.Count} recorded).");
    }

    public void AssertNothingQueued()
    {
        IReadOnlyList<QueueEnqueueItem> snapshot = _state.GetItems();
        if (snapshot.Count > 0)
        {
            throw new KernAssertionException(
                $"Expected no jobs to be queued, but {snapshot.Count} job(s) were recorded.");
        }
    }

    public async Task<int> RunPendingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IServiceProvider services = _servicesAccessor();
        KernQueueWorker worker = services.GetService<KernQueueWorker>()
            ?? throw new InvalidOperationException("Kern.Jobs is not registered in this application.");
        KernJobsOptions options = services.GetRequiredService<KernJobsOptions>();

        HashSet<string> queues = new(StringComparer.Ordinal)
        {
            options.DefaultQueue,
        };

        foreach (KernJobRegistration registration in options.Jobs)
        {
            queues.Add(registration.Options.Queue);
        }

        foreach (QueueEnqueueItem item in _state.GetItems())
        {
            queues.Add(item.Queue);
        }

        int totalProcessed = 0;
        for (int iteration = 0; iteration < _maxDrainIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int roundProcessed = 0;
            foreach (string queue in queues)
            {
                roundProcessed += await worker.ProcessOnceAsync(queue, cancellationToken);
            }

            if (roundProcessed == 0)
            {
                return totalProcessed;
            }

            totalProcessed += roundProcessed;

            foreach (QueueEnqueueItem item in _state.GetItems())
            {
                queues.Add(item.Queue);
            }
        }

        throw new KernAssertionException(
            $"Exceeded {_maxDrainIterations} drain iterations while running pending jobs. Check for self-requeueing jobs.");
    }

    public void Clear() => _state.Clear();
}

internal sealed class FakeJobState
{
    private readonly Lock _gate = new();
    private readonly List<QueueEnqueueItem> _items = [];

    public IReadOnlyList<QueueEnqueueItem> GetItems()
    {
        lock (_gate)
        {
            return [.. _items];
        }
    }

    public void Record(QueueEnqueueItem item)
    {
        lock (_gate)
        {
            _items.Add(item);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
        }
    }
}

internal sealed class RecordingQueueDriver(IQueueDriver inner, FakeJobState state) : IQueueDriver
{
    public Task EnsureSchemaAsync(CancellationToken cancellationToken) =>
        inner.EnsureSchemaAsync(cancellationToken);

    public async Task<QueueEnqueueResult> PushAsync(QueueEnqueueItem item, CancellationToken cancellationToken)
    {
        QueueEnqueueResult result = await inner.PushAsync(item, cancellationToken);
        if (result.Enqueued)
        {
            state.Record(item);
        }

        return result;
    }

    public async Task<int> PushBulkAsync(IReadOnlyList<QueueEnqueueItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);

        int enqueued = 0;
        foreach (QueueEnqueueItem item in items)
        {
            ArgumentNullException.ThrowIfNull(item);
            QueueEnqueueResult result = await inner.PushAsync(item, cancellationToken);
            if (result.Enqueued)
            {
                state.Record(item);
                enqueued++;
            }
        }

        return enqueued;
    }

    public Task<long?> FindByDeduplicationKeyAsync(
        string queue,
        string deduplicationKey,
        CancellationToken cancellationToken) =>
        inner.FindByDeduplicationKeyAsync(queue, deduplicationKey, cancellationToken);

    public Task<IReadOnlyList<ReservedJob>> ReserveBatchAsync(
        string queue,
        int batchSize,
        TimeSpan lease,
        string workerId,
        CancellationToken cancellationToken) =>
        inner.ReserveBatchAsync(queue, batchSize, lease, workerId, cancellationToken);

    public Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken) =>
        inner.ReapExpiredLeasesAsync(cancellationToken);

    public Task<bool> RenewLeaseAsync(long jobId, Guid leaseToken, TimeSpan lease, CancellationToken cancellationToken) =>
        inner.RenewLeaseAsync(jobId, leaseToken, lease, cancellationToken);

    public Task<bool> AckAsync(long jobId, Guid leaseToken, CancellationToken cancellationToken) =>
        inner.AckAsync(jobId, leaseToken, cancellationToken);

    public Task<bool> ReleaseAsync(
        long jobId,
        Guid leaseToken,
        TimeSpan delay,
        CancellationToken cancellationToken,
        bool preserveAttempt = false) =>
        inner.ReleaseAsync(jobId, leaseToken, delay, cancellationToken, preserveAttempt);

    public Task<bool> FailAsync(
        long jobId,
        Guid leaseToken,
        string exceptionType,
        string exceptionMessage,
        CancellationToken cancellationToken) =>
        inner.FailAsync(jobId, leaseToken, exceptionType, exceptionMessage, cancellationToken);

    public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken) =>
        inner.GetSizesAsync(queue, cancellationToken);

    public Task<IReadOnlyList<FailedJobRecord>> GetFailedAsync(int limit, CancellationToken cancellationToken) =>
        inner.GetFailedAsync(limit, cancellationToken);

    public Task<int> RetryFailedAsync(long? failedJobId, CancellationToken cancellationToken) =>
        inner.RetryFailedAsync(failedJobId, cancellationToken);

    public Task<int> ForgetFailedAsync(long? failedJobId, CancellationToken cancellationToken) =>
        inner.ForgetFailedAsync(failedJobId, cancellationToken);

    public Task<long> ClearAsync(string queue, CancellationToken cancellationToken) =>
        inner.ClearAsync(queue, cancellationToken);
}
