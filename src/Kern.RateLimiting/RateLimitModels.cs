namespace Kern.RateLimiting;

public sealed record RateLimitAcquireResult(
    bool Acquired,
    int CurrentCount,
    int PermitLimit,
    DateTimeOffset WindowEnd,
    TimeSpan RetryAfter);

public sealed record RateLimitBucketSummary(
    string PartitionKey,
    int HitCount,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd);
