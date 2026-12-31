using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kern.Jobs.Worker;

/// <summary>
/// Hosts <see cref="KernQueueWorker"/> inside the application host so <c>--role worker</c> nodes
/// (or monoliths with <see cref="KernJobsOptions.EnableEmbeddedWorker"/>) process queued jobs
/// and drain gracefully on SIGTERM within <see cref="HostOptions.ShutdownTimeout"/>.
/// </summary>
public sealed class KernQueueWorkerHostedService : BackgroundService
{
    private readonly KernQueueWorker _worker;
    private readonly KernJobsOptions _options;
    private readonly HostOptions? _hostOptions;
    private readonly ILogger<KernQueueWorkerHostedService> _logger;

    public KernQueueWorkerHostedService(
        KernQueueWorker worker,
        KernJobsOptions options,
        ILogger<KernQueueWorkerHostedService> logger,
        IOptions<HostOptions>? hostOptions = null)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _worker = worker;
        _options = options;
        _hostOptions = hostOptions?.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan effectiveDrain = ComputeEffectiveDrainTimeout(_options.ShutdownDrainTimeout, _hostOptions?.ShutdownTimeout);

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Starting embedded Kern queue worker on queue '{Queue}' (concurrency={Concurrency}, drainTimeout={DrainTimeout}).",
                _options.DefaultQueue,
                _options.MaxConcurrency,
                effectiveDrain);
        }

        await _worker.RunAsync(
            queue: _options.DefaultQueue,
            concurrency: _options.MaxConcurrency,
            batchSize: _options.BatchSize,
            shutdownDrainTimeout: effectiveDrain,
            cancellationToken: stoppingToken);
    }

    internal static TimeSpan ComputeEffectiveDrainTimeout(TimeSpan configuredDrain, TimeSpan? hostShutdownTimeout)
    {
        if (hostShutdownTimeout is not { } hostTimeout || hostTimeout < TimeSpan.Zero)
        {
            return configuredDrain;
        }

        // Reserve room inside HostOptions.ShutdownTimeout so unfinished jobs can release their leases cleanly.
        TimeSpan reserve = hostTimeout >= TimeSpan.FromSeconds(10)
            ? TimeSpan.FromSeconds(5)
            : TimeSpan.FromTicks(hostTimeout.Ticks / 2);
        TimeSpan maxDrain = hostTimeout > reserve ? hostTimeout - reserve : TimeSpan.Zero;
        return configuredDrain <= maxDrain ? configuredDrain : maxDrain;
    }
}
