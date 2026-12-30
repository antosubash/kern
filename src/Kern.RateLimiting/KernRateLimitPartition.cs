using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Kern.RateLimiting;

public static class KernRateLimitPartition
{
    public static string ByUserOrIp(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.User.Identity?.IsAuthenticated == true)
        {
            string? userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrWhiteSpace(userId))
            {
                return $"user:{userId}";
            }
        }

        return ByIp(context);
    }

    public static string ByIp(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Intentionally never read raw X-Forwarded-For; callers must configure ForwardedHeaders middleware.
        return $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
    }

    public static string ByUser(HttpContext context) => ByUserOrIp(context);
}
