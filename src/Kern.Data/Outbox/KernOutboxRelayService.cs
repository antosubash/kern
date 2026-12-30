using System.Diagnostics;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kern.Data.Outbox;

/// <summary>
/// Multi-node outbox relay that claims committed messages with fenced leases and dispatches each
/// to its registered <see cref="IOutboxHandler"/> inside a fresh <see cref="AsyncServiceScope"/>.
/// </summary>
public sealed partial class KernOutboxRelayService : BackgroundService
{
    private readonly IOutboxStore _store;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly KernOutboxOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernOutboxRelayService> _logger;
    private readonly string _workerId;
    private long _lastPruneTimestamp;

    public KernOutboxRelayService(
        IOutboxStore store,
        IServiceScopeFactory scopeFactory,
        KernOutboxOptions options,
        TimeProvider timeProvider,
        ILogger<KernOutboxRelayService> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _scopeFactory = scopeFactory;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _workerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";
        _lastPruneTimestamp = _timeProvider.GetTimestamp();
    }

    public async Task<OutboxRelayResult> RelayBatchAsync(CancellationToken cancellationToken = default)
    {
        await _store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<OutboxClaimedMessage> batch = await _store.ClaimBatchAsync(
            _options.BatchSize,
            _options.LeaseDuration,
            _workerId,
            cancellationToken);

        if (batch.Count == 0)
        {
            return new OutboxRelayResult(0, 0, 0, 0);
        }

        int dispatched = 0;
        int retried = 0;
        int deadLettered = 0;

        foreach (OutboxClaimedMessage claimed in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            IOutboxHandler? handler = FindHandler(scope.ServiceProvider, claimed.Kind);

            if (handler is null)
            {
                bool shouldDeadLetter = claimed.Attempts >= claimed.MaxAttempts;
                TimeSpan retryDelay = shouldDeadLetter ? TimeSpan.Zero : ComputeRetryDelay(claimed.Attempts);

                _ = await _store.FailAsync(
                    claimed.Id,
                    claimed.LeaseToken,
                    errorType: "UnknownOutboxKind",
                    errorMessage: null,
                    retryDelay,
                    shouldDeadLetter,
                    cancellationToken);

                RecordTelemetry(claimed.Kind, "unknown_kind", isError: true);
                LogDispatchFailed(_logger, claimed.Kind, claimed.Attempts, shouldDeadLetter, "UnknownOutboxKind");

                if (shouldDeadLetter)
                {
                    deadLettered++;
                }
                else
                {
                    retried++;
                }

                continue;
            }

            using Activity? activity = KernDiagnostics.OutboxSource.StartActivity(
                "kern.outbox.relay",
                ActivityKind.Producer);
            activity?.SetTag("kern.outbox.kind", claimed.Kind);

            try
            {
                await handler.DispatchAsync(claimed.ToMessage(), cancellationToken);
                _ = await _store.AckAsync(claimed.Id, claimed.LeaseToken, cancellationToken);

                activity?.SetTag("kern.outbox.outcome", "ok");
                activity?.SetStatus(ActivityStatusCode.Ok);
                KernDiagnostics.OutboxMessagesRelayed.Add(1, CreateTags(claimed.Kind, "ok"));
                dispatched++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Leave the lease to expire naturally so another node reclaims and delivers the message.
                throw;
            }
#pragma warning disable CA1031 // Relay must isolate arbitrary handler exceptions to retry or dead-letter the message.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                bool shouldDeadLetter = claimed.Attempts >= claimed.MaxAttempts;
                TimeSpan retryDelay = shouldDeadLetter ? TimeSpan.Zero : ComputeRetryDelay(claimed.Attempts);
                string errorType = ex.GetType().Name;

                // Never store or emit exception messages — they may carry payloads, emails, or secrets (Rule 14).
                _ = await _store.FailAsync(
                    claimed.Id,
                    claimed.LeaseToken,
                    errorType,
                    errorMessage: null,
                    retryDelay,
                    shouldDeadLetter,
                    cancellationToken);

                string outcome = shouldDeadLetter ? "dead_letter" : "retry";
                activity?.SetTag("kern.outbox.outcome", outcome);
                activity?.SetStatus(ActivityStatusCode.Error);
                KernDiagnostics.OutboxMessagesRelayed.Add(1, CreateTags(claimed.Kind, outcome));
                LogDispatchFailed(_logger, claimed.Kind, claimed.Attempts, shouldDeadLetter, errorType);

                if (shouldDeadLetter)
                {
                    deadLettered++;
                }
                else
                {
                    retried++;
                }
            }
        }

        return new OutboxRelayResult(batch.Count, dispatched, retried, deadLettered);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.EnableBackgroundRelay)
        {
            return;
        }

        using PeriodicTimer timer = new(_options.PollInterval, _timeProvider);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                bool hasNext = await timer.WaitForNextTickAsync(stoppingToken);
                if (!hasNext)
                {
                    break;
                }

                await DrainAvailableAsync(stoppingToken);
                await MaybePruneDispatchedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // Transient relay poll errors must not terminate the web/worker host.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogRelayLoopError(_logger, ex.GetType().Name);
            }
        }
    }

    private async Task DrainAvailableAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            OutboxRelayResult result = await RelayBatchAsync(cancellationToken);
            if (result.Claimed < _options.BatchSize)
            {
                break;
            }
        }
    }

    private async Task MaybePruneDispatchedAsync(CancellationToken cancellationToken)
    {
        if (_options.PruneDispatchedAfter is not { } maxAge)
        {
            return;
        }

        TimeSpan elapsed = _timeProvider.GetElapsedTime(_lastPruneTimestamp);
        if (elapsed < _options.PruneInterval)
        {
            return;
        }

        _lastPruneTimestamp = _timeProvider.GetTimestamp();
        _ = await _store.PruneDispatchedAsync(maxAge, cancellationToken);
    }

    private TimeSpan ComputeRetryDelay(int attempts)
    {
        int exponent = Math.Clamp(attempts - 1, 0, 30);
        double multiplier = Math.Pow(2d, exponent);
        double targetMs = _options.BaseRetryDelay.TotalMilliseconds * multiplier;
        double maxMs = _options.MaxRetryDelay.TotalMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Min(targetMs, maxMs));
    }

    private static IOutboxHandler? FindHandler(IServiceProvider services, string kind)
    {
        foreach (IOutboxHandler handler in services.GetServices<IOutboxHandler>())
        {
            if (string.Equals(handler.Kind, kind, StringComparison.Ordinal))
            {
                return handler;
            }
        }

        return null;
    }

    private static TagList CreateTags(string kind, string outcome) =>
        new()
        {
            { "kern.outbox.kind", kind },
            { "kern.outbox.outcome", outcome },
        };

    private static void RecordTelemetry(string kind, string outcome, bool isError)
    {
        using Activity? activity = KernDiagnostics.OutboxSource.StartActivity(
            "kern.outbox.relay",
            ActivityKind.Producer);
        activity?.SetTag("kern.outbox.kind", kind);
        activity?.SetTag("kern.outbox.outcome", outcome);
        activity?.SetStatus(isError ? ActivityStatusCode.Error : ActivityStatusCode.Ok);
        KernDiagnostics.OutboxMessagesRelayed.Add(1, CreateTags(kind, outcome));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Outbox dispatch failed for kind {Kind} on attempt {Attempt} (deadLetter={DeadLetter}, errorType={ErrorType}).")]
    private static partial void LogDispatchFailed(
        ILogger logger,
        string kind,
        int attempt,
        bool deadLetter,
        string errorType);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Outbox background relay loop encountered {ErrorType} and will retry.")]
    private static partial void LogRelayLoopError(ILogger logger, string errorType);
}
