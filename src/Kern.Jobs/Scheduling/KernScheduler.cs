using System.Diagnostics;
using System.Globalization;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kern.Jobs.Scheduling;

public sealed class KernScheduler : IKernScheduler
{
    private const int _maxBatchSize = 64;

    private readonly IScheduleStore _store;
    private readonly KernScheduleRegistry _registry;
    private readonly IKernQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernScheduler> _logger;

    public KernScheduler(
        IScheduleStore store,
        KernScheduleRegistry registry,
        IKernQueue queue,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<KernScheduler> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _registry = registry;
        _queue = queue;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task SyncAsync(CancellationToken cancellationToken = default)
    {
        await _store.EnsureSchemaAsync(cancellationToken);

        if (_registry.Definitions.Count == 0)
        {
            return;
        }

        await _store.SyncSchedulesAsync(
            _registry.Definitions,
            _registry.ComputeNextOccurrence,
            cancellationToken);
    }

    public async Task<int> TickOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_registry.Names.Count == 0)
        {
            return 0;
        }

        IReadOnlyList<ClaimedScheduleSlot> claimed = await _store.ClaimDueAsync(
            _registry.Names,
            _maxBatchSize,
            _registry.ComputeNextOccurrence,
            cancellationToken);

        if (claimed.Count == 0)
        {
            return 0;
        }

        int enqueuedCount = 0;

        if (claimed.Count == 1)
        {
            if (await DispatchClaimedSlotAsync(claimed[0], cancellationToken))
            {
                enqueuedCount = 1;
            }

            return enqueuedCount;
        }

        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = Math.Min(claimed.Count, 8),
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(
            claimed,
            parallelOptions,
            async (slot, token) =>
            {
                if (await DispatchClaimedSlotAsync(slot, token))
                {
                    Interlocked.Increment(ref enqueuedCount);
                }
            });

        return enqueuedCount;
    }

    private async Task<bool> DispatchClaimedSlotAsync(ClaimedScheduleSlot slot, CancellationToken cancellationToken)
    {
        if (!_registry.TryGet(slot.Name, out KernScheduleRegistry.KernScheduleEntry? entry))
        {
            return false;
        }

        string deduplicationKey = BuildDeduplicationKey(slot.Name, slot.ScheduledFor);
        QueueEnqueueResult? result = await DispatchEntryAsync(
            entry!,
            triggerKind: "scheduled",
            deduplicationKey: deduplicationKey,
            cancellationToken);

        if (result is null || !result.Enqueued)
        {
            return false;
        }

        try
        {
            await _store.RecordRunAsync(slot.Name, slot.ScheduledFor, result.JobId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Job is already enqueued; metadata recording failure must not abort sibling slots.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Schedule '{ScheduleName}' enqueued job but failed to record run metadata with {ExceptionType}.",
                    slot.Name,
                    ex.GetType().Name);
            }
        }

        return true;
    }

    public async Task<ScheduleTriggerResult> TriggerAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (!_registry.TryGet(name, out KernScheduleRegistry.KernScheduleEntry? entry))
        {
            throw new KeyNotFoundException($"Schedule '{name}' is not registered.");
        }

        await SyncAsync(cancellationToken);

        DateTimeOffset triggeredAt = _timeProvider.GetUtcNow();
        QueueEnqueueResult? result = await DispatchEntryAsync(
            entry!,
            triggerKind: "manual",
            deduplicationKey: null,
            cancellationToken);

        if (result is null)
        {
            throw new InvalidOperationException($"Schedule '{name}' failed to dispatch.");
        }

        await _store.RecordRunAsync(name, triggeredAt, result.JobId, cancellationToken);
        ScheduleState? state = await _store.GetAsync(name, cancellationToken);

        return new ScheduleTriggerResult(
            name,
            result.Enqueued,
            result.JobId,
            triggeredAt,
            state?.NextRunAt);
    }

    public async Task<IReadOnlyList<ScheduleState>> ListAsync(CancellationToken cancellationToken = default)
    {
        await SyncAsync(cancellationToken);
        return await _store.ListAsync(cancellationToken);
    }

    internal static string BuildDeduplicationKey(string scheduleName, DateTimeOffset scheduledFor) =>
        $"kern:schedule:{scheduleName}:{scheduledFor.ToUniversalTime().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}";

    private async Task<QueueEnqueueResult?> DispatchEntryAsync(
        KernScheduleRegistry.KernScheduleEntry entry,
        string triggerKind,
        string? deduplicationKey,
        CancellationToken cancellationToken)
    {
        using Activity? activity = KernDiagnostics.JobsSource.StartActivity("kern.schedule.dispatch");
        activity?.SetTag("kern.schedule.name", entry.Registration.Name);
        activity?.SetTag("kern.schedule.trigger", triggerKind);
        activity?.SetTag("kern.job.type", entry.JobName);
        activity?.SetTag("kern.job.queue", entry.Queue);

        try
        {
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            KernDispatchOptions dispatchOptions = new()
            {
                Queue = entry.Queue,
                DeduplicationKey = deduplicationKey,
            };

            QueueEnqueueResult result = await entry.Dispatcher.DispatchAsync(
                _queue,
                scope.ServiceProvider,
                dispatchOptions,
                cancellationToken);

            string outcome = result.Enqueued ? "enqueued" : "deduplicated";
            activity?.SetTag("kern.schedule.outcome", outcome);
            activity?.SetStatus(ActivityStatusCode.Ok);
            RecordTriggerMetric(entry.Registration.Name, triggerKind, outcome);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // One failing schedule factory/dispatch must not crash other schedules or the host.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            activity?.SetTag("kern.schedule.outcome", "failed");
            activity?.SetTag("error.type", ex.GetType().Name);
            activity?.SetStatus(ActivityStatusCode.Error);
            RecordTriggerMetric(entry.Registration.Name, triggerKind, "failed");

            if (_logger.IsEnabled(LogLevel.Error))
            {
                _logger.LogError(
                    "Schedule '{ScheduleName}' ({TriggerKind}) failed with {ExceptionType}.",
                    entry.Registration.Name,
                    triggerKind,
                    ex.GetType().Name);
            }

            if (string.Equals(triggerKind, "manual", StringComparison.Ordinal))
            {
                throw;
            }

            return null;
        }
    }

    private static void RecordTriggerMetric(string scheduleName, string triggerKind, string outcome)
    {
        TagList tags = new()
        {
            { "kern.schedule.name", scheduleName },
            { "kern.schedule.trigger", triggerKind },
            { "kern.schedule.outcome", outcome },
        };
        KernDiagnostics.SchedulesTriggered.Add(1, tags);
    }
}
