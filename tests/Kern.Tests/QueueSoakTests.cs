using System.Diagnostics;
using System.Globalization;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

[Collection(SoakTestGroup.Name)]
[Trait("Category", "Soak")]
public sealed class QueueSoakTests
{
    [Fact]
    public async Task LargeBacklog_ConcurrentWorkers_CompletesEveryJobExactlyOnce()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        int totalJobs = SoakTestHarness.ReadPositiveIntEnv("KERN_SOAK_JOB_COUNT", SoakTestHarness.DefaultJobCount);
        int workerCount = SoakTestHarness.ReadPositiveIntEnv("KERN_SOAK_WORKERS", SoakTestHarness.DefaultWorkerCount);
        int batchSize = Math.Clamp(totalJobs / (workerCount * 4), 16, 128);
        int perWorkerConcurrency = workerCount >= 8 ? 4 : Math.Max(2, workerCount);

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            SoakTestHarness.GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        string pooledConnectionString = SoakTestHarness.WithPooling(database.ConnectionString, maxPoolSize: Math.Max(8, perWorkerConcurrency * 2));
        SoakJobTracker tracker = new(totalJobs);
        await using ServiceProvider producerProvider = SoakTestHarness.CreateWorkerProvider(
            pooledConnectionString,
            "soak-producer",
            tracker,
            maxConcurrency: perWorkerConcurrency,
            batchSize: batchSize);

        IQueueDriver producerDriver = producerProvider.GetRequiredService<IQueueDriver>();
        IKernQueue queue = producerProvider.GetRequiredService<IKernQueue>();
        await producerDriver.EnsureSchemaAsync(cancellationToken);

        Stopwatch pushWatch = Stopwatch.StartNew();
        for (int offset = 0; offset < totalJobs; offset += SoakTestHarness.PushChunkSize)
        {
            int count = Math.Min(SoakTestHarness.PushChunkSize, totalJobs - offset);
            List<SoakRecordingJob> chunk = new(count);
            for (int i = 0; i < count; i++)
            {
                chunk.Add(new SoakRecordingJob(offset + i));
            }

            int enqueued = await queue.DispatchBulkAsync(chunk, cancellationToken: cancellationToken);
            Assert.Equal(count, enqueued);
        }

        pushWatch.Stop();

        List<ServiceProvider> workerProviders = new(workerCount);
        Stopwatch drainWatch = Stopwatch.StartNew();
        try
        {
            for (int i = 1; i <= workerCount; i++)
            {
                workerProviders.Add(SoakTestHarness.CreateWorkerProvider(
                    pooledConnectionString,
                    $"soak-node-{i}",
                    tracker,
                    maxConcurrency: perWorkerConcurrency,
                    batchSize: batchSize));
            }

            TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(60, totalJobs / 100.0));
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

            Task[] workerTasks = workerProviders
                .Select(p => p.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token))
                .ToArray();

            try
            {
                await SoakTestHarness.WaitForAllJobsAsync(tracker, totalJobs, workerTasks, timeoutCts.Token);
                await SoakTestHarness.WaitForEmptyQueueAsync(producerDriver, workerTasks, timeoutCts.Token);
            }
            finally
            {
                await workerCts.CancelAsync();
                await Task.WhenAll(workerTasks);
            }
        }
        finally
        {
            drainWatch.Stop();
            foreach (ServiceProvider provider in workerProviders)
            {
                await provider.DisposeAsync();
            }
        }

        double drainSeconds = Math.Max(drainWatch.Elapsed.TotalSeconds, 0.001);
        double jobsPerSecond = totalJobs / drainSeconds;
        SoakTestHarness.Log(string.Create(
            CultureInfo.InvariantCulture,
            $"[soak:backlog] jobs={totalJobs} workers={workerCount} batch={batchSize} perWorkerConcurrency={perWorkerConcurrency} pushMs={pushWatch.Elapsed.TotalMilliseconds:F1} drainMs={drainWatch.Elapsed.TotalMilliseconds:F1} throughput={jobsPerSecond:F1} jobs/s"));

        (int missing, int duplicates) = tracker.VerifyCounts();
        Assert.Equal(0, missing);
        Assert.Equal(0, duplicates);

        QueueSizes sizes = await producerDriver.GetSizesAsync(SoakTestHarness.DefaultQueue, cancellationToken);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Delayed);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);
    }

    [Fact]
    public async Task KilledWorkers_MidLease_FencesStaleMutationsAndReclaimsCleanly()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        int totalJobs = Math.Clamp(
            SoakTestHarness.ReadPositiveIntEnv("KERN_SOAK_JOB_COUNT", SoakTestHarness.DefaultJobCount) / 10,
            20,
            200);
        int victimCount = totalJobs / 2;

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            SoakTestHarness.GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        string pooledConnectionString = SoakTestHarness.WithPooling(database.ConnectionString, maxPoolSize: 8);
        FakeTimeProvider clock = new(SoakTestHarness.FixedNow);
        SoakJobTracker tracker = new(totalJobs);
        await using PostgresQueueDriver victimADriver = new(pooledConnectionString, clock, useClientClock: true);
        await using PostgresQueueDriver victimBDriver = new(pooledConnectionString, clock, useClientClock: true);
        await victimADriver.EnsureSchemaAsync(cancellationToken);

        List<QueueEnqueueItem> items = new(totalJobs);
        for (int i = 0; i < totalJobs; i++)
        {
            items.Add(new QueueEnqueueItem(
                SoakTestHarness.DefaultQueue,
                SoakTestHarness.SoakJobName,
                $$"""{"sequenceId":{{i}}}""",
                MaxAttempts: 3,
                Delay: TimeSpan.Zero,
                DeduplicationKey: null));
        }

        Assert.Equal(totalJobs, await victimADriver.PushBulkAsync(items, cancellationToken));

        TimeSpan lease = TimeSpan.FromSeconds(10);
        int firstHalf = victimCount / 2;
        int secondHalf = victimCount - firstHalf;

        IReadOnlyList<ReservedJob> claimedA = await victimADriver.ReserveBatchAsync(
            SoakTestHarness.DefaultQueue, firstHalf, lease, "killed-node-a", cancellationToken);
        IReadOnlyList<ReservedJob> claimedB = await victimBDriver.ReserveBatchAsync(
            SoakTestHarness.DefaultQueue, secondHalf, lease, "killed-node-b", cancellationToken);
        List<ReservedJob> staleJobs = [.. claimedA, .. claimedB];
        Assert.Equal(victimCount, staleJobs.Count);

        // Simulate abrupt mid-flight cancellation on both victim workers without settling leases.
        using (CancellationTokenSource victimCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            Task[] abortedHandlers = staleJobs.Select(async _ =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, victimCts.Token);
            }).ToArray();

            await victimCts.CancelAsync();
            foreach (Task aborted in abortedHandlers)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aborted);
            }
        }

        // Before lease expiry, surviving nodes may only claim the unreserved remainder.
        IReadOnlyList<ReservedJob> unreserved = await victimADriver.ReserveBatchAsync(
            SoakTestHarness.DefaultQueue, totalJobs, lease, "probe-node", cancellationToken);
        Assert.Equal(totalJobs - victimCount, unreserved.Count);
        foreach (ReservedJob job in unreserved)
        {
            Assert.True(await victimADriver.ReleaseAsync(job.Id, job.LeaseToken, TimeSpan.Zero, cancellationToken));
        }

        // Advance past lease expiry and reap so surviving workers reclaim the killed batch.
        clock.Advance(TimeSpan.FromSeconds(11));
        int reaped = await victimADriver.ReapExpiredLeasesAsync(cancellationToken);
        Assert.Equal(victimCount, reaped);

        await using ServiceProvider survivorA = SoakTestHarness.CreateWorkerProvider(
            pooledConnectionString, "survivor-a", tracker, maxConcurrency: 4, batchSize: 16, clock: clock, useClientClock: true);
        await using ServiceProvider survivorB = SoakTestHarness.CreateWorkerProvider(
            pooledConnectionString, "survivor-b", tracker, maxConcurrency: 4, batchSize: 16, clock: clock, useClientClock: true);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

        Task[] workerTasks =
        [
            survivorA.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token),
            survivorB.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token),
        ];

        try
        {
            await SoakTestHarness.WaitForAllJobsAsync(tracker, totalJobs, workerTasks, timeoutCts.Token);
            await SoakTestHarness.WaitForEmptyQueueAsync(victimADriver, workerTasks, timeoutCts.Token);
        }
        finally
        {
            await workerCts.CancelAsync();
            await Task.WhenAll(workerTasks);
        }

        foreach (ReservedJob stale in staleJobs)
        {
            Assert.False(await victimADriver.RenewLeaseAsync(stale.Id, stale.LeaseToken, lease, cancellationToken));
            Assert.False(await victimADriver.AckAsync(stale.Id, stale.LeaseToken, cancellationToken));
            Assert.False(await victimADriver.ReleaseAsync(stale.Id, stale.LeaseToken, TimeSpan.Zero, cancellationToken));
            Assert.False(await victimADriver.FailAsync(stale.Id, stale.LeaseToken, "Stale", "Zombie worker", cancellationToken));
        }

        (int missing, int duplicates) = tracker.VerifyCounts();
        Assert.Equal(0, missing);
        Assert.Equal(0, duplicates);

        QueueSizes sizes = await victimADriver.GetSizesAsync(SoakTestHarness.DefaultQueue, cancellationToken);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Delayed);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);

        SoakTestHarness.Log(string.Create(
            CultureInfo.InvariantCulture,
            $"[soak:killed-workers] total={totalJobs} killedMidLease={victimCount} reaped={reaped} fencedRejected={staleJobs.Count * 4}"));
    }

    [Fact]
    public async Task DatabaseRestart_MidDrain_RecoversWithoutLosingJobs()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string? pgContainer = Environment.GetEnvironmentVariable("KERN_SOAK_PG_CONTAINER");
        bool useRealRestart = !string.IsNullOrWhiteSpace(pgContainer);
        if (useRealRestart && !SoakTestHarness.IsValidContainerName(pgContainer!))
        {
            throw new ArgumentException($"Invalid container name '{pgContainer}' in KERN_SOAK_PG_CONTAINER.");
        }

        int totalJobs = useRealRestart ? 240 : 120;
        int workerCount = Math.Min(
            SoakTestHarness.ReadPositiveIntEnv("KERN_SOAK_WORKERS", SoakTestHarness.DefaultWorkerCount),
            6);
        string adminConnectionString = SoakTestHarness.GetAdminConnectionString();

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            adminConnectionString,
            cancellationToken: cancellationToken);

        string pooledConnectionString = SoakTestHarness.WithPooling(database.ConnectionString, maxPoolSize: 8);
        SoakJobTracker tracker = new(totalJobs, delay: TimeSpan.FromMilliseconds(20));
        List<ServiceProvider> workerProviders = new(workerCount);
        await using ServiceProvider observerProvider = SoakTestHarness.CreateWorkerProvider(
            pooledConnectionString,
            "restart-observer",
            tracker,
            maxConcurrency: 2,
            batchSize: 8);

        IQueueDriver observerDriver = observerProvider.GetRequiredService<IQueueDriver>();
        IKernQueue queue = observerProvider.GetRequiredService<IKernQueue>();
        await observerDriver.EnsureSchemaAsync(cancellationToken);

        List<SoakRecordingJob> jobs = new(totalJobs);
        for (int i = 0; i < totalJobs; i++)
        {
            jobs.Add(new SoakRecordingJob(i));
        }

        Assert.Equal(totalJobs, await queue.DispatchBulkAsync(jobs, cancellationToken: cancellationToken));

        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            for (int i = 1; i <= workerCount; i++)
            {
                workerProviders.Add(SoakTestHarness.CreateWorkerProvider(
                    pooledConnectionString,
                    $"restart-worker-{i}",
                    tracker,
                    maxConcurrency: 2,
                    batchSize: 4,
                    lease: TimeSpan.FromSeconds(3),
                    heartbeat: TimeSpan.FromSeconds(1),
                    reapInterval: TimeSpan.FromMilliseconds(500)));
            }

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(useRealRestart ? 120 : 60));
            using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

            Task[] workerTasks = workerProviders
                .Select(p => p.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token))
                .ToArray();

            try
            {
                int triggerThreshold = Math.Max(10, totalJobs / 10);
                while (tracker.DistinctCompleted < triggerThreshold)
                {
                    SoakTestHarness.ThrowIfAnyFaulted(workerTasks);
                    await Task.Delay(TimeSpan.FromMilliseconds(25), timeoutCts.Token);
                }

                if (useRealRestart)
                {
                    await SoakTestHarness.RestartDockerContainerAsync(pgContainer!, timeoutCts.Token);
                }
                else
                {
                    await SoakTestHarness.TerminateDatabaseBackendsAsync(
                        adminConnectionString,
                        database.DatabaseName,
                        timeoutCts.Token);
                    await Task.Delay(TimeSpan.FromMilliseconds(100), timeoutCts.Token);
                    await SoakTestHarness.TerminateDatabaseBackendsAsync(
                        adminConnectionString,
                        database.DatabaseName,
                        timeoutCts.Token);
                }

                await SoakTestHarness.WaitForAllJobsAsync(tracker, totalJobs, workerTasks, timeoutCts.Token);
                await SoakTestHarness.WaitForEmptyQueueAsync(observerDriver, workerTasks, timeoutCts.Token);
            }
            finally
            {
                await workerCts.CancelAsync();
                await Task.WhenAll(workerTasks);
            }
        }
        finally
        {
            stopwatch.Stop();
            foreach (ServiceProvider provider in workerProviders)
            {
                await provider.DisposeAsync();
            }
        }

        (int missing, int duplicates) = tracker.VerifyCounts();
        Assert.Equal(0, missing);

        QueueSizes finalSizes = await observerDriver.GetSizesAsync(SoakTestHarness.DefaultQueue, cancellationToken);
        Assert.Equal(0, finalSizes.Pending);
        Assert.Equal(0, finalSizes.Delayed);
        Assert.Equal(0, finalSizes.Reserved);
        Assert.Equal(0, finalSizes.Failed);

        string mode = useRealRestart ? "docker-restart" : "pg_terminate_backend";
        SoakTestHarness.Log(string.Create(
            CultureInfo.InvariantCulture,
            $"[soak:db-restart] mode={mode} jobs={totalJobs} workers={workerCount} elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F1} duplicateDeliveries={duplicates}"));
    }
}
