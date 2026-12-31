using System.Diagnostics;
using System.Globalization;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kern.Jobs.Worker;

internal sealed class KernQueueWorkerSettlement(
    IQueueDriver driver,
    TimeProvider timeProvider,
    ILogger logger)
{
    private static readonly TimeSpan _settlementTimeout = TimeSpan.FromSeconds(5);

    public async Task SettleAsync(
        ReservedJob job,
        KernJobRegistration registration,
        Activity? activity,
        long startTimestamp,
        bool leaseLost,
        bool overlapDeferred,
        TimeSpan overlapDeferredDelay,
        bool succeeded,
        bool permanentFailure,
        bool timedOut,
        Exception? failureException)
    {
        if (leaseLost)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Skipping settlement for job {JobId} ('{JobType}') because lease was lost.",
                    job.Id,
                    job.JobType);
            }

            RecordTelemetry(activity, job, "lease_lost", startTimestamp);
            return;
        }

        if (overlapDeferred)
        {
            await TryReleaseAsync(job, overlapDeferredDelay, preserveAttempt: true);
            RecordTelemetry(activity, job, "overlap_deferred", startTimestamp);
            return;
        }

        if (succeeded)
        {
            await TryAckAsync(job);
            RecordTelemetry(activity, job, "succeeded", startTimestamp);
            return;
        }

        if (failureException is null)
        {
            // Host shutdown interrupted job execution; preserve the attempt count so another worker retries immediately.
            await TryReleaseAsync(job, TimeSpan.Zero, preserveAttempt: true);
            RecordTelemetry(activity, job, "cancelled", startTimestamp);
            return;
        }

        if (permanentFailure)
        {
            // Never propagate JsonException messages because they can include raw job payload fragments (Rule 14).
            await TryFailAsync(job, failureException.GetType().Name, "Job payload could not be deserialized.");
            RecordTelemetry(activity, job, "failed", startTimestamp);
            return;
        }

        if (job.Attempts < job.MaxAttempts)
        {
            TimeSpan delay = GetBackoffDelay(registration.Options.Backoff, job.Attempts);
            await TryReleaseAsync(job, delay, preserveAttempt: false);
            RecordTelemetry(activity, job, "retried", startTimestamp);
            return;
        }

        string exceptionType = timedOut ? nameof(TimeoutException) : failureException.GetType().Name;
        string message = timedOut
            ? $"Job exceeded configured timeout of {registration.Options.Timeout?.ToString("c", CultureInfo.InvariantCulture)}."
            : KernJobRedactor.RedactMessage(failureException.Message);

        await TryFailAsync(job, exceptionType, message);
        RecordTelemetry(activity, job, "failed", startTimestamp);
    }

    public async Task TryAckAsync(ReservedJob job)
    {
        using CancellationTokenSource cts = new(_settlementTimeout);
        try
        {
            await driver.AckAsync(job.Id, job.LeaseToken, cts.Token);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("acknowledge job", ex);
        }
    }

    public async Task TryReleaseAsync(ReservedJob job, TimeSpan delay, bool preserveAttempt)
    {
        using CancellationTokenSource cts = new(_settlementTimeout);
        try
        {
            await driver.ReleaseAsync(job.Id, job.LeaseToken, delay, cts.Token, preserveAttempt);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("release job", ex);
        }
    }

    public async Task TryFailAsync(ReservedJob job, string exceptionType, string exceptionMessage)
    {
        using CancellationTokenSource cts = new(_settlementTimeout);
        try
        {
            await driver.FailAsync(job.Id, job.LeaseToken, exceptionType, exceptionMessage, cts.Token);
        }
        catch (Exception ex) when (IsTransient(ex) || ex is OperationCanceledException)
        {
            LogTransientWarning("fail job", ex);
        }
    }

    public void RecordTelemetry(Activity? activity, ReservedJob job, string outcome, long startTimestamp)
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
        KernDiagnostics.JobDurationMs.Record(timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds, tags);
    }

    public void LogTransientWarning(string operation, Exception ex)
    {
        if (logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "Transient error during {Operation} ({ExceptionType}); retrying.",
                operation,
                ex.GetType().Name);
        }
    }

    public static bool IsTransient(Exception ex) =>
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

    internal static async ValueTask<bool> IsPausedForMaintenanceAsync(
        Kern.Core.Maintenance.IKernMaintenanceService? maintenance,
        CancellationToken cancellationToken)
    {
        if (maintenance is null)
        {
            return false;
        }

        Kern.Core.Maintenance.MaintenanceState state = await maintenance.GetStateAsync(cancellationToken);
        return state.IsEnabled && state.PauseQueueWorkers;
    }
}
