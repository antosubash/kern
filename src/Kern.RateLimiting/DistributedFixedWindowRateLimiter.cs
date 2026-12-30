using System.Diagnostics;
using System.Threading.RateLimiting;
using Kern.Core.Diagnostics;

namespace Kern.RateLimiting;

public sealed class DistributedFixedWindowRateLimiter : RateLimiter
{
    private static readonly RateLimitLease _rejectedSyncLease = new DistributedRateLimitLease(false, TimeSpan.Zero);

    private readonly IRateLimitStore _store;
    private readonly string _policyName;
    private readonly string _fullPartitionKey;
    private readonly int _permitLimit;
    private readonly TimeSpan _window;
    private readonly TimeProvider _timeProvider;
    private long _lastActivityTimestamp;

    public DistributedFixedWindowRateLimiter(
        IRateLimitStore store,
        string policyName,
        string fullPartitionKey,
        int permitLimit,
        TimeSpan window,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);
        KernRateLimitingValidator.ValidatePartitionKey(fullPartitionKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _policyName = policyName;
        _fullPartitionKey = fullPartitionKey;
        _permitLimit = permitLimit;
        _window = window;
        _timeProvider = timeProvider;
        _lastActivityTimestamp = timeProvider.GetTimestamp();
    }

    public override TimeSpan? IdleDuration =>
        _timeProvider.GetElapsedTime(Interlocked.Read(ref _lastActivityTimestamp));

    public override RateLimiterStatistics? GetStatistics() => null;

    protected override RateLimitLease AttemptAcquireCore(int permitCount) => _rejectedSyncLease;

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitCount);

        Interlocked.Exchange(ref _lastActivityTimestamp, _timeProvider.GetTimestamp());

        using Activity? activity = KernDiagnostics.RateLimitingSource.StartActivity("kern.ratelimit.acquire");
        activity?.SetTag("kern.ratelimit.policy", _policyName);

        RateLimitAcquireResult result = await _store.TryAcquireFixedWindowAsync(
            _fullPartitionKey,
            _permitLimit,
            _window,
            permitCount,
            cancellationToken);

        string outcome = result.Acquired ? "acquired" : "rejected";
        activity?.SetTag("kern.ratelimit.outcome", outcome);

        // Never emit partition keys, IP addresses, or user IDs in traces or metrics (Rule 14).
        TagList tags = new()
        {
            { "kern.ratelimit.policy", _policyName },
            { "kern.ratelimit.outcome", outcome },
        };
        KernDiagnostics.RateLimitDecisions.Add(1, tags);

        return new DistributedRateLimitLease(result.Acquired, result.RetryAfter);
    }

    private sealed class DistributedRateLimitLease : RateLimitLease
    {
        private static readonly string[] _metadataNames = [MetadataName.RetryAfter.Name];

        private readonly TimeSpan _retryAfter;

        public DistributedRateLimitLease(bool isAcquired, TimeSpan retryAfter)
        {
            IsAcquired = isAcquired;
            _retryAfter = retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.Zero;
        }

        public override bool IsAcquired { get; }

        public override IEnumerable<string> MetadataNames => IsAcquired ? [] : _metadataNames;

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (!IsAcquired && string.Equals(metadataName, MetadataName.RetryAfter.Name, StringComparison.Ordinal))
            {
                metadata = _retryAfter;
                return true;
            }

            metadata = null;
            return false;
        }
    }
}
