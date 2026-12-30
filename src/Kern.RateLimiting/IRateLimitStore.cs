namespace Kern.RateLimiting;

public interface IRateLimitStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<RateLimitAcquireResult> TryAcquireFixedWindowAsync(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int permitCount = 1,
        CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);

    Task<bool> ResetPartitionAsync(string partitionKey, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RateLimitBucketSummary>> ListActiveAsync(
        int limit = 50,
        CancellationToken cancellationToken = default);
}
