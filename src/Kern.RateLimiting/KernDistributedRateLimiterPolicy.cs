using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

namespace Kern.RateLimiting;

public sealed class KernDistributedRateLimiterPolicy : IRateLimiterPolicy<string>
{
    private readonly KernRateLimitPolicyDefinition _policy;
    private readonly IRateLimitStore _store;
    private readonly TimeProvider _timeProvider;

    public KernDistributedRateLimiterPolicy(
        KernRateLimitPolicyDefinition policy,
        IRateLimitStore store,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _policy = policy;
        _store = store;
        _timeProvider = timeProvider;
    }

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => WriteRejectedResponseAsync;

    public RateLimitPartition<string> GetPartition(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        string rawKey = _policy.PartitionResolver(httpContext);
        string partitionKey = $"{_policy.Name}:{rawKey}";

        return RateLimitPartition.Get(
            partitionKey,
            fullKey => new DistributedFixedWindowRateLimiter(
                _store,
                _policy.Name,
                fullKey,
                _policy.PermitLimit,
                _policy.Window,
                _timeProvider));
    }

    internal static async ValueTask WriteRejectedResponseAsync(
        OnRejectedContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        HttpResponse response = context.HttpContext.Response;
        int retryAfterSeconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter)
            ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            : 1;

        if (!response.HasStarted)
        {
            response.StatusCode = StatusCodes.Status429TooManyRequests;
            response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

            // Never leak partition keys, IP addresses, or user IDs in 429 responses (Rule 14).
            await response.WriteAsJsonAsync(
                new RateLimitRejectedResponse("Too many requests.", retryAfterSeconds),
                cancellationToken: cancellationToken);
        }
    }

    private sealed record RateLimitRejectedResponse(string Error, int RetryAfterSeconds);
}
