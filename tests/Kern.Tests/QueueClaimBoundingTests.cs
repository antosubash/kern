using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class QueueClaimBoundingTests
{
    private const string _defaultQueue = "default";
    private const string _jobName = "bounding.recording";

    [Fact]
    public async Task ClaimLoop_DoesNotOverReserveBeyondChannelCapacity()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const int totalJobs = 40;
        const int maxConcurrency = 2;
        const int batchSize = 8;
        int channelCapacity = Math.Max(maxConcurrency * 2, batchSize);
        int maxAllowedReserved = channelCapacity + maxConcurrency;

        FakeTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        InMemoryQueueDriver innerDriver = new(clock);
        TrackingQueueDriver trackingDriver = new(innerDriver);
        SlowJobCounter counter = new(delay: TimeSpan.FromMilliseconds(35));

        ServiceCollection services = new();
        services.AddSingleton(counter);
        services.AddSingleton<ILogger<KernQueueWorker>>(NullLogger<KernQueueWorker>.Instance);
        services.AddSingleton<TimeProvider>(clock);
        services.AddKernJobs(options =>
        {
            options.DefaultQueue = _defaultQueue;
            options.WorkerId = "bounded-claimer";
            options.MaxConcurrency = maxConcurrency;
            options.BatchSize = batchSize;
            options.IdlePollMin = TimeSpan.FromMilliseconds(5);
            options.IdlePollMax = TimeSpan.FromMilliseconds(20);
            options.RegisterJob<SlowJob, SlowJobHandler>(name: _jobName);
        });
        services.AddSingleton<IQueueDriver>(trackingDriver);

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        List<SlowJob> jobs = Enumerable.Range(0, totalJobs).Select(static i => new SlowJob(i)).ToList();
        Assert.Equal(totalJobs, await queue.DispatchBulkAsync(jobs, cancellationToken: cancellationToken));

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

        Task workerTask = worker.RunAsync(cancellationToken: workerCts.Token);
        try
        {
            while (counter.Completed < totalJobs)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), timeoutCts.Token);
            }
        }
        finally
        {
            await workerCts.CancelAsync();
            await workerTask;
        }

        Assert.True(
            trackingDriver.MaxReserved <= maxAllowedReserved,
            $"Expected at most {maxAllowedReserved} concurrently reserved jobs (channel {channelCapacity} + concurrency {maxConcurrency}), but observed {trackingDriver.MaxReserved}.");
    }

    private sealed record SlowJob(int SequenceId) : IKernJob;

    private sealed class SlowJobCounter(TimeSpan delay)
    {
        private int _completed;

        public int Completed => Volatile.Read(ref _completed);

        public async Task RecordAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            Interlocked.Increment(ref _completed);
        }
    }

    private sealed class SlowJobHandler(SlowJobCounter counter) : IKernJobHandler<SlowJob>
    {
        public Task HandleAsync(SlowJob job, CancellationToken cancellationToken) =>
            counter.RecordAsync(cancellationToken);
    }

    private sealed class TrackingQueueDriver(IQueueDriver inner) : IQueueDriver
    {
        private int _reserved;
        private int _maxReserved;

        public int MaxReserved => Volatile.Read(ref _maxReserved);

        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => inner.EnsureSchemaAsync(cancellationToken);
        public Task<QueueEnqueueResult> PushAsync(QueueEnqueueItem item, CancellationToken cancellationToken) => inner.PushAsync(item, cancellationToken);
        public Task<int> PushBulkAsync(IReadOnlyList<QueueEnqueueItem> items, CancellationToken cancellationToken) => inner.PushBulkAsync(items, cancellationToken);
        public Task<long?> FindByDeduplicationKeyAsync(string queue, string deduplicationKey, CancellationToken cancellationToken) => inner.FindByDeduplicationKeyAsync(queue, deduplicationKey, cancellationToken);
        public Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken) => inner.ReapExpiredLeasesAsync(cancellationToken);
        public Task<bool> RenewLeaseAsync(long jobId, Guid leaseToken, TimeSpan lease, CancellationToken cancellationToken) => inner.RenewLeaseAsync(jobId, leaseToken, lease, cancellationToken);
        public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken) => inner.GetSizesAsync(queue, cancellationToken);
        public Task<IReadOnlyList<FailedJobRecord>> GetFailedAsync(int limit, CancellationToken cancellationToken) => inner.GetFailedAsync(limit, cancellationToken);
        public Task<int> RetryFailedAsync(long? failedJobId, CancellationToken cancellationToken) => inner.RetryFailedAsync(failedJobId, cancellationToken);
        public Task<int> ForgetFailedAsync(long? failedJobId, CancellationToken cancellationToken) => inner.ForgetFailedAsync(failedJobId, cancellationToken);
        public Task<long> ClearAsync(string queue, CancellationToken cancellationToken) => inner.ClearAsync(queue, cancellationToken);

        public async Task<IReadOnlyList<ReservedJob>> ReserveBatchAsync(
            string queue, int batchSize, TimeSpan lease, string workerId, CancellationToken cancellationToken)
        {
            IReadOnlyList<ReservedJob> batch = await inner.ReserveBatchAsync(queue, batchSize, lease, workerId, cancellationToken);
            if (batch.Count > 0)
            {
                int current = Interlocked.Add(ref _reserved, batch.Count);
                int observed;
                while (current > (observed = Volatile.Read(ref _maxReserved)))
                {
                    Interlocked.CompareExchange(ref _maxReserved, current, observed);
                }
            }

            return batch;
        }

        public async Task<bool> AckAsync(long jobId, Guid leaseToken, CancellationToken cancellationToken)
        {
            bool acked = await inner.AckAsync(jobId, leaseToken, cancellationToken);
            if (acked)
            {
                Interlocked.Decrement(ref _reserved);
            }

            return acked;
        }

        public async Task<bool> ReleaseAsync(
            long jobId,
            Guid leaseToken,
            TimeSpan delay,
            CancellationToken cancellationToken,
            bool preserveAttempt = false)
        {
            bool released = await inner.ReleaseAsync(jobId, leaseToken, delay, cancellationToken, preserveAttempt);
            if (released)
            {
                Interlocked.Decrement(ref _reserved);
            }

            return released;
        }

        public async Task<bool> FailAsync(
            long jobId, Guid leaseToken, string exceptionType, string exceptionMessage, CancellationToken cancellationToken)
        {
            bool failed = await inner.FailAsync(jobId, leaseToken, exceptionType, exceptionMessage, cancellationToken);
            if (failed)
            {
                Interlocked.Decrement(ref _reserved);
            }

            return failed;
        }
    }
}
