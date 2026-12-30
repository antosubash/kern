using Kern.Playground.Models;
using Microsoft.Extensions.Caching.Hybrid;

namespace Kern.Playground.Services;

public static class TaskStatsCache
{
    public const string StatsKey = "tasks:stats";

    public static ValueTask<TaskStats> GetAsync(
        HybridCache cache,
        ITaskRepository repository,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(repository);

        // Pass repository as state so the factory delegate stays static and avoids capturing locals.
        return cache.GetOrCreateAsync(
            StatsKey,
            repository,
            static (repo, ct) => ComputeAsync(repo, ct),
            cancellationToken: cancellationToken);
    }

    public static ValueTask InvalidateAsync(
        HybridCache cache,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cache);

        return cache.RemoveAsync(StatsKey, cancellationToken);
    }

    private static async ValueTask<TaskStats> ComputeAsync(
        ITaskRepository repository,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<TaskItem> items = await repository.GetAllAsync(cancellationToken);
        int completed = 0;
        foreach (TaskItem item in items)
        {
            if (item.Done)
            {
                completed++;
            }
        }

        return new TaskStats(items.Count, completed, items.Count - completed);
    }
}
