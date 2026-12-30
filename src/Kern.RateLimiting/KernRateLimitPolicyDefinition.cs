using Microsoft.AspNetCore.Http;

namespace Kern.RateLimiting;

public sealed record KernRateLimitPolicyDefinition(
    string Name,
    int PermitLimit,
    TimeSpan Window,
    Func<HttpContext, string> PartitionResolver);
