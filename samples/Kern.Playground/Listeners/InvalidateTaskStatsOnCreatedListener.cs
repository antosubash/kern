using Kern.Core.Events;
using Kern.Playground.Events;
using Kern.Playground.Services;
using Kern.Realtime;
using Microsoft.Extensions.Caching.Hybrid;

namespace Kern.Playground.Listeners;

public sealed class InvalidateTaskStatsOnCreatedListener : IKernEventListener<TaskCreatedEvent>
{
    private readonly HybridCache _cache;
    private readonly IKernBroadcaster _broadcaster;

    public InvalidateTaskStatsOnCreatedListener(HybridCache cache, IKernBroadcaster broadcaster)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(broadcaster);

        _cache = cache;
        _broadcaster = broadcaster;
    }

    public async Task HandleAsync(TaskCreatedEvent @event, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(@event);

        await TaskStatsCache.InvalidateAsync(_cache, cancellationToken);
        await _broadcaster.InvalidateAsync("tasks", cancellationToken);
    }
}
