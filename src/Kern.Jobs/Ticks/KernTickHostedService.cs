using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kern.Jobs.Ticks;

public sealed class KernTickHostedService : BackgroundService
{
    private readonly KernJobsOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernTickHostedService> _logger;

    public KernTickHostedService(
        KernJobsOptions options,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<KernTickHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        foreach (KernTick tick in _options.Ticks)
        {
            if (tick.RunOnShutdown)
            {
                await ExecuteTickAsync(tick, cancellationToken);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.Ticks.Count == 0)
        {
            return;
        }

        Task[] loops = new Task[_options.Ticks.Count];
        for (int i = 0; i < _options.Ticks.Count; i++)
        {
            loops[i] = RunTickLoopAsync(_options.Ticks[i], stoppingToken);
        }

        await Task.WhenAll(loops);
    }

    private async Task RunTickLoopAsync(KernTick tick, CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(tick.Every, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await ExecuteTickAsync(tick, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown requested.
        }
    }

    private async Task ExecuteTickAsync(KernTick tick, CancellationToken cancellationToken)
    {
        try
        {
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            await tick.ExecuteAsync(scope.ServiceProvider, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown interrupted tick execution.
        }
#pragma warning disable CA1031 // One failing tick must not terminate the host or sibling ticks.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (_logger.IsEnabled(LogLevel.Error))
            {
                _logger.LogError(
                    "Tick '{TickName}' failed with {ExceptionType}.",
                    tick.Name,
                    ex.GetType().Name);
            }
        }
    }
}
