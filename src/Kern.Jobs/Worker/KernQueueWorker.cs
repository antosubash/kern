using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kern.Jobs.Worker;

public sealed class KernQueueWorker
{
    private const int _maxErrorMessageLength = 512;
    private static readonly TimeSpan _transientRetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _settlementTimeout = TimeSpan.FromSeconds(5);

    private readonly IQueueDriver _driver;
    private readonly KernJobRegistry _registry;
    private readonly KernJobsOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernQueueWorker> _logger;

    public KernQueueWorker(
        IQueueDriver driver,
        KernJobRegistry registry,
        KernJobsOptions options,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<KernQueueWorker> logger)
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
    }

    public async Task<int> ProcessOnceAsync(string? queue = null, CancellationToken cancellationToken = default)
    {
        string targetQueue = ValidateQueue(queue ?? _options.DefaultQueue);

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

    public async Task RunAsync(
        string? queue = null,
        int? concurrency = null,
        int? batchSize = null,
        CancellationToken cancellationToken = default)
    {
        string targetQueue = ValidateQueue(queue ?? _options.DefaultQueue);
        int workerCount = concurrency ?? _options.MaxConcurrency;
        int effectiveBatchSize = batchSize ?? _options.BatchSize;

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(effectiveBatchSize);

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

        Task[] consumers = new Task[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            consumers[i] = ConsumeLoopAsync(channel.Reader, cancellationToken);
        }

        try
        {
            await ClaimLoopAsync(targetQueue, effectiveBatchSize, channelCapacity, channel.Reader, channel.Writer, cancellationToken);
        }
        finally
        {
            channel.Writer.TryComplete();
            await Task.WhenAll(consumers);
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
            catch (Exception ex) when (IsTransient(ex))
            {
                LogTransientWarning("ensure schema", ex);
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

                    foreach (ReservedJob job in claimed)
                    {
                        await writer.WriteAsync(job, cancellationToken);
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
            catch (Exception ex) when (IsTransient(ex))
            {
                LogTransientWarning("claim batch", ex);
                if (!await DelayTransientAsync(cancellationToken))
                {
                    break;
                }
            }
        }
    }

    private async Task ConsumeLoopAsync(ChannelReader<ReservedJob> reader, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (ReservedJob job in reader.ReadAllAsync(cancellationToken))
            {
                await ExecuteJobAsync(job, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Graceful shutdown requested.
        }
    }

    private async Task DrainUnreadAsync(ChannelReader<ReservedJob> reader)
    {
        while (reader.TryRead(out ReservedJob? job))
        {
            await TryReleaseAsync(job, TimeSpan.Zero);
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

            await TryFailAsync(
                job,
                "UnregisteredJobException",
                $"Job type '{job.JobType}' is not registered.");
            RecordJobTelemetry(activity, job, "unregistered", startTimestamp);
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

        Task heartbeatTask = RenewLeaseLoopAsync(
            job,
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

        bool succeeded = false;
        bool permanentFailure = false;
        bool timedOut = false;
        Exception? failureException = null;

        try
        {
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            KernJobRegistry.IJobInvoker invoker = _registry.GetInvoker(registration);
            await invoker.InvokeAsync(scope.ServiceProvider, job.PayloadJson, jobCts.Token);
            succeeded = true;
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
            await heartbeatStopCts.CancelAsync();
            await heartbeatTask;
        }

        if (Volatile.Read(ref leaseLostFlag) != 0)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Skipping settlement for job {JobId} ('{JobType}') because lease was lost.",
                    job.Id,
                    job.JobType);
            }

            RecordJobTelemetry(activity, job, "lease_lost", startTimestamp);
            return;
        }

        if (succeeded)
        {
            await TryAckAsync(job);
            RecordJobTelemetry(activity, job, "succeeded", startTimestamp);
            return;
        }

        if (failureException is null)
        {
            await TryReleaseAsync(job, TimeSpan.Zero);
            RecordJobTelemetry(activity, job, "cancelled", startTimestamp);
            return;
        }

        if (permanentFailure)
        {
            // Never propagate JsonException messages because they can include raw job payload fragments.
            await TryFailAsync(job, failureException.GetType().Name, "Job payload could not be deserialized.");
            RecordJobTelemetry(activity, job, "failed", startTimestamp);
            return;
        }

        if (job.Attempts < job.MaxAttempts)
        {
            TimeSpan delay = GetBackoffDelay(registration.Options.Backoff, job.Attempts);
            await TryReleaseAsync(job, delay);
            RecordJobTelemetry(activity, job, "retried", startTimestamp);
            return;
        }

        string exceptionType = timedOut ? nameof(TimeoutException) : failureException.GetType().Name;
        string message = timedOut
            ? $"Job exceeded configured timeout of {registration.Options.Timeout?.ToString("c", CultureInfo.InvariantCulture)}."
            : SanitizeMessage(failureException.Message);

        await TryFailAsync(job, exceptionType, message);
        RecordJobTelemetry(activity, job, "failed", startTimestamp);
    }

    private void RecordJobTelemetry(Activity? activity, ReservedJob job, string outcome, long startTimestamp)
    {
        activity?.SetTag("kern.job.outcome", outcome);
        if (outcome is "failed" or "unregistered")
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }

        TagList tags = new()
        {
            { "kern.job.type", job.JobType },
            { "kern.job.queue", job.Queue },
            { "kern.job.outcome", outcome },
        };
        KernDiagnostics.JobsExecuted.Add(1, tags);
        KernDiagnostics.JobDurationMs.Record(_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds, tags);
    }

    private async Task RenewLeaseLoopAsync(
        ReservedJob job,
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
                    bool renewed = await _driver.RenewLeaseAsync(
                        job.Id,
                        job.LeaseToken,
                        _options.Lease,
                        stopToken);

                    if (!renewed)
                    {
                        onLeaseLost();
                        return;
                    }
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (IsTransient(ex))
                {
                    LogTransientWarning("renew lease", ex);
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // Heartbeat stopped cleanly.
        }
    }

    private async Task TryAckAsync(ReservedJob job)
    {
        using CancellationTokenSource cts = new(_settlementTimeout);
        try
        {
            await _driver.AckAsync(job.Id, job.LeaseToken, cts.Token);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("acknowledge job", ex);
        }
    }

    private async Task TryReleaseAsync(ReservedJob job, TimeSpan delay)
    {
        using CancellationTokenSource cts = new(_settlementTimeout);
        try
        {
            await _driver.ReleaseAsync(job.Id, job.LeaseToken, delay, cts.Token);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("release job", ex);
        }
    }

    private async Task TryFailAsync(ReservedJob job, string exceptionType, string exceptionMessage)
    {
        using CancellationTokenSource cts = new(_settlementTimeout);
        try
        {
            await _driver.FailAsync(job.Id, job.LeaseToken, exceptionType, exceptionMessage, cts.Token);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("fail job", ex);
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

    private void LogTransientWarning(string operation, Exception ex)
    {
        if (_logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning(
                "Transient error during {Operation} ({ExceptionType}); retrying.",
                operation,
                ex.GetType().Name);
        }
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

    private static bool IsTransient(Exception ex) =>
        ex is NpgsqlException or TimeoutException or InvalidOperationException;

    private static TimeSpan GetBackoffDelay(IReadOnlyList<TimeSpan> backoff, int attempts)
    {
        if (backoff.Count == 0)
        {
            return TimeSpan.Zero;
        }

        int index = Math.Clamp(attempts - 1, 0, backoff.Count - 1);
        return backoff[index];
    }

    private static string SanitizeMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Job execution failed.";
        }

        string singleLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length > _maxErrorMessageLength
            ? singleLine[.._maxErrorMessageLength]
            : singleLine;
    }
}
