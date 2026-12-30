using System.Diagnostics;
using System.Text.Json;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kern.Jobs.Workflows;

internal sealed class WorkflowAdvanceJobHandler : IKernJobHandler<WorkflowAdvanceJob>
{
    private const int _maxErrorMessageLength = 512;
    private static readonly TimeSpan _settlementTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _contentionDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _minHeartbeatInterval = TimeSpan.FromMilliseconds(50);

    private readonly IWorkflowStore _store;
    private readonly KernWorkflowRegistry _registry;
    private readonly IKernQueue _queue;
    private readonly KernJobsOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorkflowAdvanceJobHandler> _logger;

    public WorkflowAdvanceJobHandler(
        IWorkflowStore store,
        KernWorkflowRegistry registry,
        IKernQueue queue,
        KernJobsOptions options,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<WorkflowAdvanceJobHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _registry = registry;
        _queue = queue;
        _options = options;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task HandleAsync(WorkflowAdvanceJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        await _store.EnsureSchemaAsync(cancellationToken);

        LeasedWorkflowRun? leased = await _store.TryAcquireRunLeaseAsync(
            job.RunId,
            _options.WorkerId,
            _options.Lease,
            cancellationToken);

        if (leased is null)
        {
            await RequeueIfActiveAsync(job.RunId, cancellationToken);
            return;
        }

        long startTimestamp = _timeProvider.GetTimestamp();
        using Activity? activity = KernDiagnostics.WorkflowsSource.StartActivity("kern.workflow.advance");
        activity?.SetTag("kern.workflow.name", leased.WorkflowName);
        activity?.SetTag("kern.workflow.queue", leased.Queue);

        if (!_registry.TryGet(leased.WorkflowName, out KernWorkflowRegistration? registration) || registration is null)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Failing workflow run {RunId} because workflow '{WorkflowName}' is not registered.",
                    leased.RunId,
                    leased.WorkflowName);
            }

            await TryFailPermanentlyAsync(
                leased,
                "UnregisteredWorkflowException",
                $"Workflow '{leased.WorkflowName}' is not registered.");
            RecordWorkflowTelemetry(activity, leased, "unregistered", startTimestamp);
            return;
        }

        TimeSpan effectiveLease = registration.Options.Lease < _options.Lease
            ? registration.Options.Lease
            : _options.Lease;
        TimeSpan heartbeatInterval = ComputeHeartbeatInterval(effectiveLease);

        using CancellationTokenSource execCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using CancellationTokenSource heartbeatStopCts = new();
        int leaseLostFlag = 0;

        Task heartbeatTask = RenewLeaseLoopAsync(
            leased,
            effectiveLease,
            heartbeatInterval,
            () =>
            {
                Volatile.Write(ref leaseLostFlag, 1);
                try
                {
                    execCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Execution completed concurrently with lease loss.
                }
            },
            heartbeatStopCts.Token);

        bool succeeded = false;
        WorkflowSuspendedException? suspended = null;
        bool leaseLostInRun = false;
        bool hostCancelled = false;
        Exception? failureException = null;

        try
        {
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            KernWorkflowRegistry.IWorkflowInvoker invoker = _registry.GetInvoker(registration);
            WorkflowRun run = new(leased, _store);
            await invoker.InvokeAsync(scope.ServiceProvider, run, leased.InputJson, execCts.Token);
            succeeded = true;
        }
        catch (WorkflowSuspendedException ex)
        {
            suspended = ex;
        }
        catch (WorkflowLeaseLostException)
        {
            leaseLostInRun = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            hostCancelled = true;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref leaseLostFlag) != 0)
        {
            leaseLostInRun = true;
        }
#pragma warning disable CA1031 // Workflow runner must isolate arbitrary handler exceptions to retry or fail the run.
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

        // Handle suspension before checking leaseLostFlag because SuspendFor* commits with the lease cleared,
        // which can race with a concurrent heartbeat tick observing no held lease.
        if (suspended is not null)
        {
            await ScheduleWakeupAsync(leased, suspended);
            RecordWorkflowTelemetry(activity, leased, "suspended", startTimestamp);
            return;
        }

        if (leaseLostInRun || Volatile.Read(ref leaseLostFlag) != 0)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Skipping settlement for workflow run {RunId} ('{WorkflowName}') because lease was lost.",
                    leased.RunId,
                    leased.WorkflowName);
            }

            RecordWorkflowTelemetry(activity, leased, "lease_lost", startTimestamp);
            return;
        }

        if (hostCancelled)
        {
            RecordWorkflowTelemetry(activity, leased, "cancelled", startTimestamp);
            return;
        }

        if (succeeded)
        {
            await TryCompleteRunAsync(leased);
            RecordWorkflowTelemetry(activity, leased, "completed", startTimestamp);
            return;
        }

        if (failureException is WorkflowReplayException replayException)
        {
            await TryFailPermanentlyAsync(
                leased,
                replayException.GetType().Name,
                SanitizeMessage(replayException.Message));
            RecordWorkflowTelemetry(activity, leased, "failed", startTimestamp);
            return;
        }

        if (failureException is JsonException jsonException)
        {
            // Never propagate JsonException messages because they can include raw workflow payloads.
            await TryFailPermanentlyAsync(
                leased,
                jsonException.GetType().Name,
                "Workflow input or step payload could not be deserialized.");
            RecordWorkflowTelemetry(activity, leased, "failed", startTimestamp);
            return;
        }

        if (failureException is not null)
        {
            string outcome = await RecordFailureAndScheduleRetryAsync(leased, registration.Options, failureException);
            RecordWorkflowTelemetry(activity, leased, outcome, startTimestamp);
        }
    }

    private async Task RequeueIfActiveAsync(Guid runId, CancellationToken cancellationToken)
    {
        WorkflowRunDetails? details = await _store.GetDetailsAsync(runId, cancellationToken);
        if (details is null || IsTerminal(details.Run.Status))
        {
            return;
        }

        await _queue.DispatchAsync(
            new WorkflowAdvanceJob(runId),
            new KernDispatchOptions
            {
                Queue = details.Run.Queue,
                Delay = _contentionDelay,
                DeduplicationKey = $"wf-contend:{runId:N}",
            },
            cancellationToken);
    }

    private async Task ScheduleWakeupAsync(LeasedWorkflowRun leased, WorkflowSuspendedException suspended)
    {
        if (suspended.Delay is not { } delay)
        {
            return;
        }

        using CancellationTokenSource settlementCts = new(_settlementTimeout);
        TimeSpan normalizedDelay = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;

        try
        {
            await _queue.DispatchAsync(
                new WorkflowAdvanceJob(leased.RunId),
                new KernDispatchOptions
                {
                    Queue = leased.Queue,
                    Delay = normalizedDelay,
                    DeduplicationKey = suspended.DedupKey,
                },
                settlementCts.Token);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("schedule workflow wake-up", ex);
        }
    }

    private async Task TryCompleteRunAsync(LeasedWorkflowRun leased)
    {
        using CancellationTokenSource settlementCts = new(_settlementTimeout);
        try
        {
            await _store.CompleteRunAsync(leased.RunId, leased.LeaseToken, settlementCts.Token);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("complete workflow run", ex);
        }
    }

    private async Task TryFailPermanentlyAsync(
        LeasedWorkflowRun leased,
        string failureType,
        string failureMessage)
    {
        using CancellationTokenSource settlementCts = new(_settlementTimeout);
        try
        {
            await _store.FailRunPermanentlyAsync(
                leased.RunId,
                leased.LeaseToken,
                failureType,
                failureMessage,
                settlementCts.Token);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("fail workflow run", ex);
        }
    }

    private async Task<string> RecordFailureAndScheduleRetryAsync(
        LeasedWorkflowRun leased,
        KernWorkflowOptions workflowOptions,
        Exception failureException)
    {
        using CancellationTokenSource settlementCts = new(_settlementTimeout);
        try
        {
            WorkflowFailureOutcome outcome = await _store.RecordFailureOrRetryAsync(
                leased.RunId,
                leased.LeaseToken,
                failureException.GetType().Name,
                SanitizeMessage(failureException.Message),
                workflowOptions.MaxAttempts,
                settlementCts.Token);

            if (outcome.LeaseValid && !outcome.Terminal)
            {
                TimeSpan backoff = GetBackoffDelay(workflowOptions.Backoff, outcome.FailureCount);
                await _queue.DispatchAsync(
                    new WorkflowAdvanceJob(leased.RunId),
                    new KernDispatchOptions
                    {
                        Queue = leased.Queue,
                        Delay = backoff,
                        DeduplicationKey = $"wf-retry:{leased.RunId:N}:{outcome.FailureCount}",
                    },
                    settlementCts.Token);
                return "retried";
            }

            return outcome.LeaseValid ? "failed" : "lease_lost";
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("record workflow failure", ex);
            return "failed";
        }
    }

    private void RecordWorkflowTelemetry(Activity? activity, LeasedWorkflowRun leased, string outcome, long startTimestamp)
    {
        activity?.SetTag("kern.workflow.outcome", outcome);
        if (outcome is "failed" or "unregistered")
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }

        TagList tags = new()
        {
            { "kern.workflow.name", leased.WorkflowName },
            { "kern.workflow.queue", leased.Queue },
            { "kern.workflow.outcome", outcome },
        };
        KernDiagnostics.WorkflowsAdvanced.Add(1, tags);
        KernDiagnostics.WorkflowDurationMs.Record(_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds, tags);
    }

    private async Task RenewLeaseLoopAsync(
        LeasedWorkflowRun leased,
        TimeSpan leaseDuration,
        TimeSpan heartbeatInterval,
        Action onLeaseLost,
        CancellationToken stopToken)
    {
        using PeriodicTimer timer = new(heartbeatInterval, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stopToken))
            {
                try
                {
                    bool renewed = await _store.RenewRunLeaseAsync(
                        leased.RunId,
                        leased.LeaseToken,
                        leaseDuration,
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
                    LogTransientWarning("renew workflow lease", ex);
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // Heartbeat stopped cleanly.
        }
    }

    private void LogTransientWarning(string operation, Exception ex)
    {
        if (_logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning(
                "Transient error during {Operation} ({ExceptionType}).",
                operation,
                ex.GetType().Name);
        }
    }

    private static TimeSpan ComputeHeartbeatInterval(TimeSpan effectiveLease)
    {
        TimeSpan third = TimeSpan.FromTicks(Math.Max(1, effectiveLease.Ticks / 3));
        if (third >= _minHeartbeatInterval)
        {
            return third;
        }

        TimeSpan half = TimeSpan.FromTicks(Math.Max(1, effectiveLease.Ticks / 2));
        return _minHeartbeatInterval < half ? _minHeartbeatInterval : half;
    }

    private static bool IsTerminal(WorkflowStatus status) =>
        status is WorkflowStatus.Completed or WorkflowStatus.Failed or WorkflowStatus.Cancelled;

    private static bool IsTransient(Exception ex) =>
        ex is NpgsqlException or TimeoutException or InvalidOperationException;

    private static TimeSpan GetBackoffDelay(IReadOnlyList<TimeSpan> backoff, int failureCount)
    {
        if (backoff.Count == 0)
        {
            return TimeSpan.Zero;
        }

        int index = Math.Clamp(failureCount - 1, 0, backoff.Count - 1);
        return backoff[index];
    }

    private static string SanitizeMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Workflow execution failed.";
        }

        string singleLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length > _maxErrorMessageLength
            ? singleLine[.._maxErrorMessageLength]
            : singleLine;
    }
}
