using System.Collections.Concurrent;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Kern.Tests;

public sealed class QueueResilienceTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _defaultQueue = "default";
    private const string _recordingJobName = "resilience.recording";

    [Fact]
    public async Task LargeBacklog_FourConcurrentWorkers_ProcessesAllJobsExactlyOnce()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const int totalJobs = 1000;
        const int workerCount = 4;

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        RecordingJobTracker tracker = new();

        await using ServiceProvider producerProvider = CreateWorkerProvider(
            database.ConnectionString,
            "producer",
            tracker,
            maxConcurrency: 4,
            batchSize: 16,
            idlePollMin: TimeSpan.FromMilliseconds(15),
            idlePollMax: TimeSpan.FromMilliseconds(100));

        IQueueDriver producerDriver = producerProvider.GetRequiredService<IQueueDriver>();
        IKernQueue queue = producerProvider.GetRequiredService<IKernQueue>();
        await producerDriver.EnsureSchemaAsync(cancellationToken);

        List<RecordingJob> jobs = new(totalJobs);
        for (int i = 0; i < totalJobs; i++)
        {
            jobs.Add(new RecordingJob(i));
        }

        int enqueued = await queue.DispatchBulkAsync(jobs, cancellationToken: cancellationToken);
        Assert.Equal(totalJobs, enqueued);

        List<ServiceProvider> workerProviders = new(workerCount);
        try
        {
            for (int i = 1; i <= workerCount; i++)
            {
                workerProviders.Add(CreateWorkerProvider(
                    database.ConnectionString,
                    $"node-{i}",
                    tracker,
                    maxConcurrency: 4,
                    batchSize: 16,
                    idlePollMin: TimeSpan.FromMilliseconds(15),
                    idlePollMax: TimeSpan.FromMilliseconds(100)));
            }

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

            Task[] workerTasks = new Task[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                KernQueueWorker worker = workerProviders[i].GetRequiredService<KernQueueWorker>();
                workerTasks[i] = worker.RunAsync(cancellationToken: workerCts.Token);
            }

            try
            {
                while (tracker.Counts.Count < totalJobs)
                {
                    foreach (Task workerTask in workerTasks)
                    {
                        if (workerTask.IsFaulted)
                        {
                            await workerTask;
                        }
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(25), timeoutCts.Token);
                }
            }
            finally
            {
                await workerCts.CancelAsync();
                await Task.WhenAll(workerTasks);
            }
        }
        finally
        {
            foreach (ServiceProvider provider in workerProviders)
            {
                await provider.DisposeAsync();
            }
        }

        Assert.Equal(totalJobs, tracker.Counts.Count);
        Assert.All(tracker.Counts.Values, static attempts => Assert.Equal(1, attempts));

        QueueSizes sizes = await producerDriver.GetSizesAsync(_defaultQueue, cancellationToken);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Delayed);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);
    }

    [Fact]
    public async Task KilledWorker_ExpiredLeaseReclaimedAndStaleFenceRejected()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        await using PostgresQueueDriver nodeADriver = new(database.ConnectionString, clock, useClientClock: true);
        await using PostgresQueueDriver nodeBDriver = new(database.ConnectionString, clock, useClientClock: true);

        await nodeADriver.EnsureSchemaAsync(cancellationToken);

        QueueEnqueueResult enqueued = await nodeADriver.PushAsync(
            new QueueEnqueueItem(
                _defaultQueue,
                _recordingJobName,
                "{\"sequenceId\":1}",
                MaxAttempts: 3,
                Delay: TimeSpan.Zero,
                DeduplicationKey: null),
            cancellationToken);

        Assert.True(enqueued.Enqueued);
        Assert.NotNull(enqueued.JobId);

        TimeSpan lease = TimeSpan.FromSeconds(10);

        // Node A claims the job and stalls mid-flight without calling ack/release/fail.
        IReadOnlyList<ReservedJob> claimedA = await nodeADriver.ReserveBatchAsync(
            _defaultQueue,
            batchSize: 1,
            lease,
            workerId: "node-a",
            cancellationToken);

        ReservedJob jobA = Assert.Single(claimedA);
        Assert.Equal(enqueued.JobId.Value, jobA.Id);
        Assert.Equal(1, jobA.Attempts);

        IReadOnlyList<ReservedJob> claimedBeforeExpiry = await nodeBDriver.ReserveBatchAsync(
            _defaultQueue,
            batchSize: 1,
            lease,
            workerId: "node-b",
            cancellationToken);

        Assert.Empty(claimedBeforeExpiry);

        clock.Advance(TimeSpan.FromSeconds(11));

        int reaped = await nodeBDriver.ReapExpiredLeasesAsync(cancellationToken);
        Assert.Equal(1, reaped);

        IReadOnlyList<ReservedJob> claimedB = await nodeBDriver.ReserveBatchAsync(
            _defaultQueue,
            batchSize: 1,
            lease,
            workerId: "node-b",
            cancellationToken);

        ReservedJob jobB = Assert.Single(claimedB);
        Assert.Equal(jobA.Id, jobB.Id);
        Assert.Equal(2, jobB.Attempts);
        Assert.NotEqual(jobA.LeaseToken, jobB.LeaseToken);

        // Zombie Node A wakes up after reclaim; every fenced mutation with the stale token must be rejected.
        Assert.False(await nodeADriver.RenewLeaseAsync(jobA.Id, jobA.LeaseToken, lease, cancellationToken));
        Assert.False(await nodeADriver.AckAsync(jobA.Id, jobA.LeaseToken, cancellationToken));
        Assert.False(await nodeADriver.ReleaseAsync(jobA.Id, jobA.LeaseToken, TimeSpan.Zero, cancellationToken));
        Assert.False(await nodeADriver.FailAsync(jobA.Id, jobA.LeaseToken, "Stale", "Zombie", cancellationToken));

        Assert.True(await nodeBDriver.AckAsync(jobB.Id, jobB.LeaseToken, cancellationToken));

        QueueSizes sizes = await nodeBDriver.GetSizesAsync(_defaultQueue, cancellationToken);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Delayed);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);
    }

    [Fact]
    public async Task DatabaseConnectionSever_WorkerReconnectsAndDrainsAllJobs()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const int totalJobs = 25;
        string adminConnectionString = GetAdminConnectionString();

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            adminConnectionString,
            cancellationToken: cancellationToken);

        TaskCompletionSource firstJobStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingJobTracker tracker = new(
            delay: TimeSpan.FromMilliseconds(15),
            onBeforeDelay: () => firstJobStarted.TrySetResult());

        await using ServiceProvider workerProvider = CreateWorkerProvider(
            database.ConnectionString,
            "node-reconnect",
            tracker,
            maxConcurrency: 2,
            batchSize: 4,
            idlePollMin: TimeSpan.FromMilliseconds(20),
            idlePollMax: TimeSpan.FromMilliseconds(100),
            lease: TimeSpan.FromSeconds(3),
            heartbeat: TimeSpan.FromSeconds(1),
            reapInterval: TimeSpan.FromMilliseconds(500));

        IQueueDriver driver = workerProvider.GetRequiredService<IQueueDriver>();
        IKernQueue queue = workerProvider.GetRequiredService<IKernQueue>();
        KernQueueWorker worker = workerProvider.GetRequiredService<KernQueueWorker>();

        await driver.EnsureSchemaAsync(cancellationToken);

        List<RecordingJob> jobs = new(totalJobs);
        for (int i = 0; i < totalJobs; i++)
        {
            jobs.Add(new RecordingJob(i));
        }

        int enqueued = await queue.DispatchBulkAsync(jobs, cancellationToken: cancellationToken);
        Assert.Equal(totalJobs, enqueued);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
        using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

        Task workerTask = worker.RunAsync(cancellationToken: workerCts.Token);

        try
        {
            await firstJobStarted.Task.WaitAsync(timeoutCts.Token);

            await TerminateDatabaseBackendsAsync(adminConnectionString, database.DatabaseName, timeoutCts.Token);

            while (tracker.Counts.Count < totalJobs)
            {
                if (workerTask.IsFaulted)
                {
                    await workerTask;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), timeoutCts.Token);
            }

            // Wait for any final in-flight acknowledgements to commit before cancelling the worker.
            while (true)
            {
                if (workerTask.IsFaulted)
                {
                    await workerTask;
                }

                QueueSizes currentSizes;
                try
                {
                    currentSizes = await driver.GetSizesAsync(_defaultQueue, timeoutCts.Token);
                }
                catch (NpgsqlException) when (!timeoutCts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), timeoutCts.Token);
                    continue;
                }

                if (currentSizes.Pending == 0 &&
                    currentSizes.Delayed == 0 &&
                    currentSizes.Reserved == 0 &&
                    currentSizes.Failed == 0)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), timeoutCts.Token);
            }
        }
        finally
        {
            await workerCts.CancelAsync();
            await workerTask;
        }

        Assert.Equal(totalJobs, tracker.Counts.Count);
        for (int i = 0; i < totalJobs; i++)
        {
            Assert.True(
                tracker.Counts.TryGetValue(i, out int attempts) && attempts >= 1,
                $"Expected job sequence {i} to execute at least once.");
        }

        QueueSizes finalSizes = await driver.GetSizesAsync(_defaultQueue, cancellationToken);
        Assert.Equal(0, finalSizes.Pending);
        Assert.Equal(0, finalSizes.Delayed);
        Assert.Equal(0, finalSizes.Reserved);
        Assert.Equal(0, finalSizes.Failed);
    }

    [Fact]
    public async Task ConcurrentEnsureSchema_WhileProcessingQueue_DoesNotDeadlock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const int iterations = 50;

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        await using PostgresQueueDriver queueDriver = new(database.ConnectionString, TimeProvider.System);
        await queueDriver.EnsureSchemaAsync(cancellationToken);

        Task schemaLoop = Task.Run(async () =>
        {
            for (int i = 0; i < iterations; i++)
            {
                await using PostgresQueueDriver freshDriver = new(database.ConnectionString, TimeProvider.System);
                await freshDriver.EnsureSchemaAsync(cancellationToken);
            }
        }, cancellationToken);

        Task dmlLoop = Task.Run(async () =>
        {
            for (int i = 0; i < iterations; i++)
            {
                QueueEnqueueResult pushed = await queueDriver.PushAsync(
                    new QueueEnqueueItem(
                        _defaultQueue,
                        _recordingJobName,
                        $$"""{"sequenceId":{{i}}}""",
                        MaxAttempts: 3,
                        Delay: TimeSpan.Zero,
                        DeduplicationKey: null),
                    cancellationToken);

                Assert.True(pushed.Enqueued);

                IReadOnlyList<ReservedJob> reserved = await queueDriver.ReserveBatchAsync(
                    _defaultQueue,
                    batchSize: 1,
                    TimeSpan.FromSeconds(10),
                    workerId: "schema-race-worker",
                    cancellationToken);

                ReservedJob job = Assert.Single(reserved);
                Assert.True(await queueDriver.AckAsync(job.Id, job.LeaseToken, cancellationToken));
            }
        }, cancellationToken);

        await Task.WhenAll(schemaLoop, dmlLoop);

        QueueSizes sizes = await queueDriver.GetSizesAsync(_defaultQueue, cancellationToken);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Delayed);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);
    }

    private static ServiceProvider CreateWorkerProvider(
        string connectionString,
        string workerId,
        RecordingJobTracker tracker,
        int maxConcurrency,
        int batchSize,
        TimeSpan idlePollMin,
        TimeSpan idlePollMax,
        TimeSpan? lease = null,
        TimeSpan? heartbeat = null,
        TimeSpan? reapInterval = null)
    {
        ServiceCollection services = new();
        services.AddSingleton(tracker);
        services.AddSingleton<ILogger<KernQueueWorker>>(NullLogger<KernQueueWorker>.Instance);
        services.AddKernJobs(options =>
        {
            options.DefaultQueue = _defaultQueue;
            options.WorkerId = workerId;
            options.PostgresConnectionString = connectionString;
            options.MaxConcurrency = maxConcurrency;
            options.BatchSize = batchSize;
            options.Lease = lease ?? TimeSpan.FromSeconds(30);
            options.Heartbeat = heartbeat ?? TimeSpan.FromSeconds(10);
            options.ReapInterval = reapInterval ?? TimeSpan.FromSeconds(15);
            options.IdlePollMin = idlePollMin;
            options.IdlePollMax = idlePollMax;
            options.RegisterJob<RecordingJob, RecordingJobHandler>(name: _recordingJobName);
        });

        return services.BuildServiceProvider();
    }

    private static async Task TerminateDatabaseBackendsAsync(
        string adminConnectionString,
        string databaseName,
        CancellationToken cancellationToken)
    {
        NpgsqlConnectionStringBuilder builder = new(adminConnectionString)
        {
            Pooling = false,
        };

        await using NpgsqlConnection adminConnection = new(builder.ConnectionString);
        await adminConnection.OpenAsync(cancellationToken);

        await using NpgsqlCommand command = new(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @dbName AND pid <> pg_backend_pid();",
            adminConnection);
        command.Parameters.AddWithValue("dbName", databaseName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed record RecordingJob(int SequenceId) : IKernJob;

    private sealed class RecordingJobTracker
    {
        private readonly TimeSpan? _delay;
        private readonly Action? _onBeforeDelay;

        public RecordingJobTracker(TimeSpan? delay = null, Action? onBeforeDelay = null)
        {
            _delay = delay;
            _onBeforeDelay = onBeforeDelay;
        }

        public ConcurrentDictionary<int, int> Counts { get; } = new();

        public async Task RecordAsync(int sequenceId, CancellationToken cancellationToken)
        {
            Counts.AddOrUpdate(sequenceId, 1, static (_, existing) => existing + 1);
            _onBeforeDelay?.Invoke();

            if (_delay is { } delay && delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private sealed class RecordingJobHandler : IKernJobHandler<RecordingJob>
    {
        private readonly RecordingJobTracker _tracker;

        public RecordingJobHandler(RecordingJobTracker tracker)
        {
            _tracker = tracker;
        }

        public Task HandleAsync(RecordingJob job, CancellationToken cancellationToken) =>
            _tracker.RecordAsync(job.SequenceId, cancellationToken);
    }
}
