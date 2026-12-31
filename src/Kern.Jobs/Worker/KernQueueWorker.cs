using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Kern.Core.Diagnostics;
using Kern.Core.Locks;
using Kern.Core.Maintenance;
using Kern.Jobs.Middleware;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kern.Jobs.Worker;

public sealed class KernQueueWorker
{
    private static readonly TimeSpan _transientRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly IQueueDriver _driver;
    private readonly KernJobRegistry _registry;
    private readonly KernJobsOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernQueueWorker> _logger;
    private readonly IKernLock? _distributedLock;
    private readonly IKernMaintenanceService? _maintenance;
    private readonly KernQueueWorkerSettlement _settlement;

    public KernQueueWorker(
        IQueueDriver driver,
        KernJobRegistry registry,
        KernJobsOptions options,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<KernQueueWorker> logger,
        IKernLock? distributedLock = null,
        IKernMaintenanceService? maintenance = null)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _driver = driver;
        _registry = registry;
        _options = options;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
        _distributedLock = distributedLock;
        _maintenance = maintenance;
        _settlement = new KernQueueWorkerSettlement(driver, timeProvider, logger);
    }

    public async Task<int> ProcessOnceAsync(string? queue = null, CancellationToken cancellationToken = default)
    {
        string targetQueue = ValidateQueue(queue ?? _options.DefaultQueue);
        if (await KernQueueWorkerSettlement.IsPausedForMaintenanceAsync(_maintenance, cancellationToken))
        {
            return 0;
        }

        await _driver.EnsureSchemaAsync(cancellationToken);
        await _driver.ReapExpiredLeasesAsync(cancellationToken);

        IReadOnlyList<ReservedJob> claimed = await _driver.ReserveBatchAsync(
            targetQueue,
            _options.BatchSize,
            _options.Lease,
            _options.WorkerId,
            cancellationToken);

        if (claimed.Count == 0)
        {
            return 0;
        }

        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = _options.MaxConcurrency,
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(
            claimed,
            parallelOptions,
            async (job, token) => await ExecuteJobAsync(job, token));
        return claimed.Count;
    }

    public Task RunAsync(
        string? queue = null,
        int? concurrency = null,
        int? batchSize = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(queue, concurrency, batchSize, shutdownDrainTimeout: null, cancellationToken);

    public async Task RunAsync(
        string? queue,
        int? concurrency,
        int? batchSize,
        TimeSpan? shutdownDrainTimeout,
        CancellationToken cancellationToken = default)
    {
        string targetQueue = ValidateQueue(queue ?? _options.DefaultQueue);
        int workerCount = concurrency ?? _options.MaxConcurrency;
        int effectiveBatchSize = batchSize ?? _options.BatchSize;
        TimeSpan effectiveDrainTimeout = shutdownDrainTimeout ?? _options.ShutdownDrainTimeout;

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(effectiveBatchSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(effectiveDrainTimeout, TimeSpan.Zero);

        if (!await EnsureSchemaWithRetryAsync(cancellationToken))
        {
            return;
        }

        int channelCapacity = Math.Max(workerCount * 2, effectiveBatchSize);
        Channel<ReservedJob> channel = Channel.CreateBounded<ReservedJob>(
            new BoundedChannelOptions(channelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = true,
                SingleReader = false
            });

        using CancellationTokenSource inFlightCts = new();
        Task[] consumers = new Task[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            consumers[i] = ConsumeLoopAsync(channel.Reader, cancellationToken, inFlightCts.Token);
        }

        try
        {
            await ClaimLoopAsync(targetQueue, effectiveBatchSize, channelCapacity, channel.Reader, channel.Writer, cancellationToken);
        }
        finally
        {
            channel.Writer.TryComplete();
            await DrainUnreadAsync(channel.Reader);
            await AwaitConsumersWithDrainAsync(consumers, inFlightCts, effectiveDrainTimeout);
            await DrainUnreadAsync(channel.Reader);
        }
    }

    private async Task<bool> EnsureSchemaWithRetryAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _driver.EnsureSchemaAsync(cancellationToken);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (KernQueueWorkerSettlement.IsTransient(ex))
            {
                _settlement.LogTransientWarning("ensure schema", ex);
                if (!await DelayTransientAsync(cancellationToken))
                {
                    return false;
                }
            }
        }

        return false;
    }

    private async Task ClaimLoopAsync(
        string queue,
        int batchSize,
        int channelCapacity,
        ChannelReader<ReservedJob> reader,
        ChannelWriter<ReservedJob> writer,
        CancellationToken cancellationToken)
    {
        bool hasReaped = false;
        long lastReapTimestamp = _timeProvider.GetTimestamp();
        TimeSpan idleDelay = _options.IdlePollMin;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!hasReaped || _timeProvider.GetElapsedTime(lastReapTimestamp) >= _options.ReapInterval)
                {
                    await _driver.ReapExpiredLeasesAsync(cancellationToken);
                    hasReaped = true;
                    lastReapTimestamp = _timeProvider.GetTimestamp();
                }

                if (await KernQueueWorkerSettlement.IsPausedForMaintenanceAsync(_maintenance, cancellationToken))
                {
                    await Task.Delay(AddJitter(idleDelay), _timeProvider, cancellationToken);
                    continue;
                }

                // Wait for channel capacity before reserving so leases do not sit idle without heartbeats.
                int availableSlots = channelCapacity - reader.Count;
                if (availableSlots <= 0)
                {
                    if (!await writer.WaitToWriteAsync(cancellationToken))
                    {
                        break;
                    }

                    availableSlots = channelCapacity - reader.Count;
                }

                int claimSize = Math.Clamp(availableSlots, 1, batchSize);
                IReadOnlyList<ReservedJob> claimed = await _driver.ReserveBatchAsync(
                    queue,
                    claimSize,
                    _options.Lease,
                    _options.WorkerId,
                    cancellationToken);

                if (claimed.Count > 0)
                {
                    idleDelay = _options.IdlePollMin;
                    for (int i = 0; i < claimed.Count; i++)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            await ReleaseBatchAsync(claimed, i);
                            return;
                        }

                        try
                        {
                            await writer.WriteAsync(claimed[i], cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            await ReleaseBatchAsync(claimed, i);
                            return;
                        }
                    }

                    continue;
                }

                TimeSpan sleep = AddJitter(idleDelay);
                TimeSpan doubled = idleDelay + idleDelay;
                idleDelay = doubled > _options.IdlePollMax ? _options.IdlePollMax : doubled;

                await Task.Delay(sleep, _timeProvider, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (KernQueueWorkerSettlement.IsTransient(ex))
            {
                _settlement.LogTransientWarning("claim batch", ex);
                if (!await DelayTransientAsync(cancellationToken))
                {
                    break;
                }
            }
        }
    }

    private async Task ConsumeLoopAsync(
        ChannelReader<ReservedJob> reader,
        CancellationToken stopClaimingToken,
        CancellationToken inFlightToken)
    {
        await foreach (ReservedJob job in reader.ReadAllAsync(CancellationToken.None))
        {
            if (stopClaimingToken.IsCancellationRequested)
            {
                await _settlement.TryReleaseAsync(job, TimeSpan.Zero, preserveAttempt: true);
                break;
            }

            await ExecuteJobAsync(job, inFlightToken);
        }
    }

    private async Task AwaitConsumersWithDrainAsync(
        Task[] consumers,
        CancellationTokenSource inFlightCts,
        TimeSpan drainTimeout)
    {
        Task allConsumers = Task.WhenAll(consumers);
        if (allConsumers.IsCompleted)
        {
            await allConsumers;
            return;
        }

        if (drainTimeout == TimeSpan.Zero)
        {
            await inFlightCts.CancelAsync();
            await allConsumers;
            return;
        }

        using CancellationTokenSource delayCts = new();
        Task delayTask = Task.Delay(drainTimeout, _timeProvider, delayCts.Token);
        Task finished = await Task.WhenAny(allConsumers, delayTask);
        if (finished == allConsumers)
        {
            await delayCts.CancelAsync();
            await allConsumers;
            return;
        }

        await inFlightCts.CancelAsync();
        await allConsumers;
    }

    private async Task ReleaseBatchAsync(IReadOnlyList<ReservedJob> claimed, int startIndex)
    {
        for (int i = startIndex; i < claimed.Count; i++)
        {
            await _settlement.TryReleaseAsync(claimed[i], TimeSpan.Zero, preserveAttempt: true);
        }
    }

    private async Task DrainUnreadAsync(ChannelReader<ReservedJob> reader)
    {
        while (reader.TryRead(out ReservedJob? job))
        {
            await _settlement.TryReleaseAsync(job, TimeSpan.Zero, preserveAttempt: true);
        }
    }

    private async Task ExecuteJobAsync(ReservedJob job, CancellationToken hostCancellationToken)
    {
        long startTimestamp = _timeProvider.GetTimestamp();
        using Activity? activity = KernDiagnostics.JobsSource.StartActivity("kern.job.execute");
        activity?.SetTag("kern.job.type", job.JobType);
        activity?.SetTag("kern.job.queue", job.Queue);
        activity?.SetTag("kern.job.attempt", job.Attempts);

        if (!_registry.TryGet(job.JobType, out KernJobRegistration? registration) || registration is null)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Failing job {JobId} on queue '{Queue}' because job type '{JobType}' is not registered.",
                    job.Id,
                    job.Queue,
                    job.JobType);
            }

            await _settlement.TryFailAsync(job, "UnregisteredJobException", $"Job type '{job.JobType}' is not registered.");
            _settlement.RecordTelemetry(activity, job, "unregistered", startTimestamp);
            return;
        }

        using CancellationTokenSource? timeoutCts = registration.Options.Timeout is { } timeout
            ? new CancellationTokenSource(timeout, _timeProvider)
            : null;
        using CancellationTokenSource jobCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(hostCancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(hostCancellationToken);
        using CancellationTokenSource heartbeatStopCts = new();

        int leaseLostFlag = 0;
        IKernLockLease? overlapLease = null;
        Task? heartbeatTask = null;

        bool succeeded = false;
        bool overlapDeferred = false;
        TimeSpan overlapDeferredDelay = registration.Options.OverlapReleaseDelay;
        bool permanentFailure = false;
        bool timedOut = false;
        Exception? failureException = null;

        try
        {
            KernJobRegistry.IJobInvoker invoker = _registry.GetInvoker(registration);
            object deserializedJob = invoker.Deserialize(job.PayloadJson);

            KernJobOverlapLock.OverlapLockResult lockResult = await KernJobOverlapLock.TryAcquireAsync(
                _distributedLock,
                registration,
                deserializedJob,
                activity,
                jobCts.Token);

            if (!lockResult.IsAcquired)
            {
                overlapDeferred = true;
            }
            else
            {
                overlapLease = lockResult.Lease;
                await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
                KernJobExecutionContext? execContext = scope.ServiceProvider.GetService<KernJobExecutionContext>();
                if (execContext is not null)
                {
                    execContext.JobId = job.Id;
                    execContext.Attempt = job.Attempts;
                    execContext.MaxAttempts = job.MaxAttempts;
                }

                heartbeatTask = RenewLeaseLoopAsync(
                    job,
                    overlapLease,
                    registration.Options.OverlapLockTtl,
                    execContext,
                    () =>
                    {
                        Volatile.Write(ref leaseLostFlag, 1);
                        try
                        {
                            jobCts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Execution completed concurrently with lease loss.
                        }
                    },
                    heartbeatStopCts.Token);

                try
                {
                    await KernJobMiddlewarePipeline.InvokeAsync(
                        _options.MiddlewareTypes, scope.ServiceProvider, job, deserializedJob,
                        token => invoker.InvokeAsync(scope.ServiceProvider, deserializedJob, token), jobCts.Token);
                    if (execContext?.OverlapDeferredDelay is { } deferredDelay)
                    {
                        overlapDeferred = true;
                        overlapDeferredDelay = deferredDelay;
                    }
                    else
                    {
                        succeeded = true;
                    }
                }
                finally
                {
                    await heartbeatStopCts.CancelAsync();
                    await heartbeatTask;
                    heartbeatTask = null;
                }
            }
        }
        catch (JsonException ex)
        {
            permanentFailure = true;
            failureException = ex;
        }
        catch (OperationCanceledException) when (hostCancellationToken.IsCancellationRequested)
        {
            // Host shutdown interrupted job execution; release after heartbeat stops if lease is still held.
        }
        catch (OperationCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested)
        {
            timedOut = true;
            failureException = ex;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref leaseLostFlag) != 0)
        {
            // Lease was lost during execution; settlement will be skipped below.
        }
#pragma warning disable CA1031 // Worker must isolate arbitrary handler exceptions to retry or dead-letter the job.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failureException = ex;
        }
        finally
        {
            if (heartbeatTask is not null)
            {
                await heartbeatStopCts.CancelAsync();
                await heartbeatTask;
            }

            if (overlapLease is not null)
            {
                await overlapLease.DisposeAsync();
            }
        }

        await _settlement.SettleAsync(
            job,
            registration,
            activity,
            startTimestamp,
            Volatile.Read(ref leaseLostFlag) != 0,
            overlapDeferred,
            overlapDeferredDelay,
            succeeded,
            permanentFailure,
            timedOut,
            failureException);
    }

    private async Task RenewLeaseLoopAsync(
        ReservedJob job,
        IKernLockLease? overlapLease,
        TimeSpan overlapLockTtl,
        KernJobExecutionContext? execContext,
        Action onLeaseLost,
        CancellationToken stopToken)
    {
        using PeriodicTimer timer = new(_options.Heartbeat, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stopToken))
            {
                try
                {
                    bool renewed = await _driver.RenewLeaseAsync(job.Id, job.LeaseToken, _options.Lease, stopToken);
                    if (!renewed)
                    {
                        onLeaseLost();
                        return;
                    }

                    if (overlapLease is not null)
                    {
                        bool lockRenewed = await overlapLease.RenewAsync(overlapLockTtl, stopToken);
                        if (!lockRenewed)
                        {
                            onLeaseLost();
                            return;
                        }
                    }

                    if (execContext is not null)
                    {
                        bool innerLockRenewed = await execContext.RenewActiveOverlapLeaseAsync(stopToken);
                        if (!innerLockRenewed)
                        {
                            onLeaseLost();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (KernQueueWorkerSettlement.IsTransient(ex))
                {
                    _settlement.LogTransientWarning("renew lease", ex);
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // Heartbeat stopped cleanly.
        }
    }

    private async Task<bool> DelayTransientAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_transientRetryDelay, _timeProvider, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private TimeSpan AddJitter(TimeSpan delay)
    {
        int maxJitterMs = Math.Min((int)Math.Max(0, delay.TotalMilliseconds * 0.25), 100);
        if (maxJitterMs <= 0)
        {
            return delay;
        }

        int jitterMs = RandomNumberGenerator.GetInt32(0, maxJitterMs + 1);
        TimeSpan jittered = delay + TimeSpan.FromMilliseconds(jitterMs);
        return jittered > _options.IdlePollMax ? _options.IdlePollMax : jittered;
    }

    private static string ValidateQueue(string queue)
    {
        if (!KernJobsValidator.IsValidQueueName(queue))
        {
            throw new ArgumentException(
                $"Queue name '{queue}' must match '^[a-z][a-z0-9:._-]*$'.",
                nameof(queue));
        }

        return queue;
    }
}
