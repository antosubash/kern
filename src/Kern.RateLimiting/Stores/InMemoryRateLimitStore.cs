namespace Kern.RateLimiting.Stores;

public sealed class InMemoryRateLimitStore : IRateLimitStore
{
    private const int _maxListLimit = 1000;

    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string PartitionKey, long WindowStartMs), (int HitCount, DateTimeOffset WindowEnd)> _buckets = [];

    public InMemoryRateLimitStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public string DriverName => "memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<RateLimitAcquireResult> TryAcquireFixedWindowAsync(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int permitCount = 1,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernRateLimitingValidator.ValidateAcquireArguments(partitionKey, permitLimit, window, permitCount);

        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();
        (DateTimeOffset windowStart, DateTimeOffset windowEnd) = KernRateLimitingValidator.ComputeFixedWindow(now, window);
        long windowStartMs = windowStart.ToUnixTimeMilliseconds();
        (string PartitionKey, long WindowStartMs) bucketKey = (partitionKey, windowStartMs);

        lock (_gate)
        {
            if (_buckets.TryGetValue(bucketKey, out (int HitCount, DateTimeOffset WindowEnd) existing))
            {
                if (permitCount <= permitLimit - existing.HitCount)
                {
                    int updatedCount = existing.HitCount + permitCount;
                    _buckets[bucketKey] = (updatedCount, windowEnd);
                    return Task.FromResult(new RateLimitAcquireResult(true, updatedCount, permitLimit, windowEnd, TimeSpan.Zero));
                }

                TimeSpan retryAfter = windowEnd > now ? windowEnd - now : TimeSpan.Zero;
                return Task.FromResult(new RateLimitAcquireResult(false, existing.HitCount, permitLimit, windowEnd, retryAfter));
            }

            if (permitCount <= permitLimit)
            {
                _buckets[bucketKey] = (permitCount, windowEnd);
                return Task.FromResult(new RateLimitAcquireResult(true, permitCount, permitLimit, windowEnd, TimeSpan.Zero));
            }

            TimeSpan rejectedRetryAfter = windowEnd > now ? windowEnd - now : TimeSpan.Zero;
            return Task.FromResult(new RateLimitAcquireResult(false, 0, permitLimit, windowEnd, rejectedRetryAfter));
        }
    }

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();

        lock (_gate)
        {
            List<(string PartitionKey, long WindowStartMs)> expired = [];
            foreach (KeyValuePair<(string PartitionKey, long WindowStartMs), (int HitCount, DateTimeOffset WindowEnd)> entry in _buckets)
            {
                if (entry.Value.WindowEnd <= now)
                {
                    expired.Add(entry.Key);
                }
            }

            foreach ((string PartitionKey, long WindowStartMs) key in expired)
            {
                _buckets.Remove(key);
            }

            return Task.FromResult(expired.Count);
        }
    }

    public Task<bool> ResetPartitionAsync(string partitionKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernRateLimitingValidator.ValidatePartitionKey(partitionKey);

        lock (_gate)
        {
            List<(string PartitionKey, long WindowStartMs)> matching = [];
            foreach ((string PartitionKey, long WindowStartMs) key in _buckets.Keys)
            {
                if (string.Equals(key.PartitionKey, partitionKey, StringComparison.Ordinal))
                {
                    matching.Add(key);
                }
            }

            foreach ((string PartitionKey, long WindowStartMs) key in matching)
            {
                _buckets.Remove(key);
            }

            return Task.FromResult(matching.Count > 0);
        }
    }

    public Task<IReadOnlyList<RateLimitBucketSummary>> ListActiveAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, _maxListLimit);

        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();

        lock (_gate)
        {
            IReadOnlyList<RateLimitBucketSummary> results =
            [
                .. _buckets
                    .Where(entry => entry.Value.WindowEnd > now)
                    .OrderByDescending(static entry => entry.Value.HitCount)
                    .ThenByDescending(static entry => entry.Value.WindowEnd)
                    .Take(limit)
                    .Select(static entry => new RateLimitBucketSummary(
                        entry.Key.PartitionKey,
                        entry.Value.HitCount,
                        DateTimeOffset.FromUnixTimeMilliseconds(entry.Key.WindowStartMs),
                        entry.Value.WindowEnd)),
            ];

            return Task.FromResult(results);
        }
    }
}
