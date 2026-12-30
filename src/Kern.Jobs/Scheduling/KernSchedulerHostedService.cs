using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kern.Jobs.Scheduling;

public sealed class KernSchedulerHostedService : BackgroundService
{
    private readonly KernJobsOptions _options;
    private readonly IKernScheduler _scheduler;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernSchedulerHostedService> _logger;

    public KernSchedulerHostedService(
        KernJobsOptions options,
        IKernScheduler scheduler,
        TimeProvider timeProvider,
        ILogger<KernSchedulerHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _scheduler = scheduler;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.Schedules.Count == 0)
        {
            return;
        }

        bool synced = await TrySyncAsync(stoppingToken);
        using PeriodicTimer timer = new(_options.SchedulePollInterval, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (!synced)
                {
                    synced = await TrySyncAsync(stoppingToken);
                    if (!synced)
                    {
                        continue;
                    }
                }

                await TryTickOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown requested.
        }
    }

    private async Task<bool> TrySyncAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _scheduler.SyncAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
#pragma warning disable CA1031 // Transient database failures must not terminate the web/worker host.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Schedule synchronization failed with {ExceptionType}; will retry on next poll.",
                    ex.GetType().Name);
            }

            return false;
        }
    }

    private async Task TryTickOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = await _scheduler.TickOnceAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown requested.
        }
#pragma warning disable CA1031 // Transient scheduler poll errors must not terminate the host.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (_logger.IsEnabled(LogLevel.Error))
            {
                _logger.LogError(
                    "Scheduler poll failed with {ExceptionType}.",
                    ex.GetType().Name);
            }
        }
    }
}
