using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kern.Tests;

public sealed class GracefulDrainTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _queueName = "default";
    private const string _jobName = "drain.test";

    [Fact]
    public async Task InMemory_ShutdownMidJob_ReleasesLeaseWithPreservedAttemptAndSecondWorkerCompletes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        InMemoryQueueDriver sharedDriver = new(TimeProvider.System);
        await RunShutdownReleasesLeaseScenarioAsync(sharedDriver, connectionString: null, ct);
    }

    [Fact]
    public async Task Postgres_ShutdownMidJob_ReleasesLeaseWithPreservedAttemptAndSecondWorkerCompletes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        await using PostgresQueueDriver inspectorDriver = new(database.ConnectionString, TimeProvider.System);
        await RunShutdownReleasesLeaseScenarioAsync(inspectorDriver, database.ConnectionString, ct);
    }

    [Fact]
    public async Task InMemory_ShutdownWithinDrainWindow_CompletesInFlightAndStopsClaimingNewJobs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        InMemoryQueueDriver sharedDriver = new(TimeProvider.System);

        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allowFirstToFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int completedCount = 0;

        await using ServiceProvider provider = CreateWorkerProvider(
            sharedDriver,
            connectionString: null,
            workerId: "drain-graceful",
            maxConcurrency: 1,
            batchSize: 1,
            drainTimeout: TimeSpan.FromSeconds(5),
            onExecute: async (job, token) =>
            {
                if (job.Id == 1)
                {
                    firstStarted.TrySetResult();
                    await allowFirstToFinish.Task.WaitAsync(token);
                }

                Interlocked.Increment(ref completedCount);
            });

        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        _ = await queue.DispatchAsync(new DrainJob(1), cancellationToken: ct);
        _ = await queue.DispatchAsync(new DrainJob(2), cancellationToken: ct);

        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();
        using CancellationTokenSource stopCts = new();
        Task workerTask = worker.RunAsync(cancellationToken: stopCts.Token);

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await stopCts.CancelAsync();
        allowFirstToFinish.TrySetResult();

        await workerTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(1, completedCount);
        QueueSizes sizes = await sharedDriver.GetSizesAsync(_queueName, ct);
        Assert.Equal(1, sizes.Pending);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);
    }

    [Fact]
    public async Task HostedService_StopAsync_ClampsDrainTimeoutInsideHostShutdownTimeoutAndReleasesLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        InMemoryQueueDriver driver = new(TimeProvider.System);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using ServiceProvider provider = CreateWorkerProvider(
            driver,
            connectionString: null,
            workerId: "hosted-clamp",
            maxConcurrency: 1,
            batchSize: 1,
            drainTimeout: TimeSpan.FromSeconds(30),
            onExecute: async (_, token) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                    throw;
                }
            });

        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        _ = await queue.DispatchAsync(new DrainJob(99), cancellationToken: ct);

        KernQueueWorkerHostedService hostedService = new(
            provider.GetRequiredService<KernQueueWorker>(),
            provider.GetRequiredService<KernJobsOptions>(),
            NullLogger<KernQueueWorkerHostedService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new Microsoft.Extensions.Hosting.HostOptions
            {
                ShutdownTimeout = TimeSpan.FromMilliseconds(200),
            }));

        await hostedService.StartAsync(ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await hostedService.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.True(cancelled.Task.IsCompleted);

        QueueSizes sizes = await driver.GetSizesAsync(_queueName, ct);
        Assert.Equal(1, sizes.Pending);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);
    }

    private static async Task RunShutdownReleasesLeaseScenarioAsync(
        IQueueDriver sharedOrInspectorDriver,
        string? connectionString,
        CancellationToken ct)
    {
        TaskCompletionSource worker1Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource worker1Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource worker2Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int observedWorker2Attempt = -1;

        await using ServiceProvider worker1Provider = CreateWorkerProvider(
            sharedOrInspectorDriver,
            connectionString,
            workerId: "worker-1",
            maxConcurrency: 1,
            batchSize: 1,
            drainTimeout: TimeSpan.FromMilliseconds(50),
            onExecute: async (_, token) =>
            {
                worker1Started.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    worker1Cancelled.TrySetResult();
                    throw;
                }
            });

        await using ServiceProvider worker2Provider = CreateWorkerProvider(
            sharedOrInspectorDriver,
            connectionString,
            workerId: "worker-2",
            maxConcurrency: 1,
            batchSize: 1,
            drainTimeout: TimeSpan.FromSeconds(2),
            onExecute: (job, _) =>
            {
                Volatile.Write(ref observedWorker2Attempt, job.Id);
                worker2Completed.TrySetResult();
                return Task.CompletedTask;
            });

        await sharedOrInspectorDriver.EnsureSchemaAsync(ct);

        IKernQueue queue = worker1Provider.GetRequiredService<IKernQueue>();
        _ = await queue.DispatchAsync(new DrainJob(42), cancellationToken: ct);

        KernQueueWorker worker1 = worker1Provider.GetRequiredService<KernQueueWorker>();
        using CancellationTokenSource worker1StopCts = new();
        Task worker1Task = worker1.RunAsync(cancellationToken: worker1StopCts.Token);

        await worker1Started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Simulate SIGTERM mid-job.
        await worker1StopCts.CancelAsync();
        await worker1Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await worker1Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // The lease must be released immediately without waiting for the 60s lease expiry,
        // and the attempt counter must have been preserved back to 0 so worker 2 claims it as attempt #1.
        QueueSizes afterShutdown = await sharedOrInspectorDriver.GetSizesAsync(_queueName, ct);
        Assert.Equal(1, afterShutdown.Pending);
        Assert.Equal(0, afterShutdown.Reserved);
        Assert.Equal(0, afterShutdown.Failed);

        IReadOnlyList<ReservedJob> probe = await sharedOrInspectorDriver.ReserveBatchAsync(
            _queueName,
            batchSize: 1,
            TimeSpan.FromSeconds(60),
            workerId: "probe",
            ct);
        ReservedJob probedJob = Assert.Single(probe);
        Assert.Equal(1, probedJob.Attempts);
        Assert.True(await sharedOrInspectorDriver.ReleaseAsync(
            probedJob.Id,
            probedJob.LeaseToken,
            TimeSpan.Zero,
            ct,
            preserveAttempt: true));

        KernQueueWorker worker2 = worker2Provider.GetRequiredService<KernQueueWorker>();
        using CancellationTokenSource worker2StopCts = new();
        Task worker2Task = worker2.RunAsync(cancellationToken: worker2StopCts.Token);
        try
        {
            await worker2Completed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await worker2StopCts.CancelAsync();
            await worker2Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        Assert.Equal(42, observedWorker2Attempt);
        QueueSizes finalSizes = await sharedOrInspectorDriver.GetSizesAsync(_queueName, ct);
        Assert.Equal(0, finalSizes.Pending);
        Assert.Equal(0, finalSizes.Reserved);
        Assert.Equal(0, finalSizes.Failed);
    }

    private static ServiceProvider CreateWorkerProvider(
        IQueueDriver? sharedInMemoryDriver,
        string? connectionString,
        string workerId,
        int maxConcurrency,
        int batchSize,
        TimeSpan drainTimeout,
        Func<DrainJob, CancellationToken, Task> onExecute)
    {
        ServiceCollection services = new();
        services.AddSingleton(new DrainJobHandlerState(onExecute));
        services.AddSingleton<ILogger<KernQueueWorker>>(NullLogger<KernQueueWorker>.Instance);
        services.AddKernJobs(options =>
        {
            options.DefaultQueue = _queueName;
            options.WorkerId = workerId;
            options.PostgresConnectionString = connectionString;
            options.MaxConcurrency = maxConcurrency;
            options.BatchSize = batchSize;
            options.Lease = TimeSpan.FromSeconds(60);
            options.Heartbeat = TimeSpan.FromSeconds(15);
            options.IdlePollMin = TimeSpan.FromMilliseconds(10);
            options.IdlePollMax = TimeSpan.FromMilliseconds(25);
            options.ShutdownDrainTimeout = drainTimeout;
            options.RegisterJob<DrainJob, DrainJobHandler>(name: _jobName);
        });

        if (connectionString is null && sharedInMemoryDriver is not null)
        {
            services.AddSingleton(sharedInMemoryDriver);
        }

        return services.BuildServiceProvider();
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed record DrainJob(int Id) : IKernJob;

    private sealed record DrainJobHandlerState(Func<DrainJob, CancellationToken, Task> OnExecute);

    private sealed class DrainJobHandler(DrainJobHandlerState state) : IKernJobHandler<DrainJob>
    {
        public Task HandleAsync(DrainJob job, CancellationToken cancellationToken) =>
            state.OnExecute(job, cancellationToken);
    }
}
