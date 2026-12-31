using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Auth;

public static class KernAuthStepUpExtensions
{
    private const long _maxFutureClockSkewSeconds = 60;

    /// <summary>
    /// Requires the caller to have an interactive cookie session authenticated within
    /// <paramref name="maxAge"/> (defaults to <see cref="KernAuthDefaults.DefaultStepUpMaxAge"/>).
    /// Returns <c>401 Unauthorized</c> if unauthenticated and <c>403 Forbidden</c> with
    /// <c>error: "step_up_required"</c> if missing, stale, or authenticated via API token.
    /// </summary>
    public static RouteHandlerBuilder RequireRecentAuthentication(
        this RouteHandlerBuilder builder,
        TimeSpan? maxAge = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        TimeSpan effectiveMaxAge = maxAge ?? KernAuthDefaults.DefaultStepUpMaxAge;
        if (effectiveMaxAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge), "Step-up max age must be greater than zero.");
        }

        int maxAgeSeconds = (int)Math.Max(1, Math.Ceiling(effectiveMaxAge.TotalSeconds));

        return builder.AddEndpointFilter(async (invocationContext, next) =>
        {
            HttpContext httpContext = invocationContext.HttpContext;
            if (httpContext.User.Identity?.IsAuthenticated != true)
            {
                return Results.Unauthorized();
            }

            TimeProvider timeProvider = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            if (!HasRecentAuthentication(httpContext.User, timeProvider, effectiveMaxAge))
            {
                return Results.Json(
                    new
                    {
                        error = KernAuthDefaults.StepUpRequiredError,
                        message = "Recent authentication is required to perform this action.",
                        maxAgeSeconds,
                    },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return await next(invocationContext);
        });
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="principal"/> is an interactive session
    /// carrying a valid <c>auth_time</c> claim within <paramref name="maxAge"/>.
    /// </summary>
    public static bool HasRecentAuthentication(
        this ClaimsPrincipal principal,
        TimeProvider timeProvider,
        TimeSpan maxAge)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (maxAge <= TimeSpan.Zero || principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        // API bearer tokens cannot satisfy interactive step-up re-authentication.
        if (!string.IsNullOrWhiteSpace(principal.FindFirstValue(KernAuthDefaults.ApiTokenIdClaimType)))
        {
            return false;
        }

        DateTimeOffset? authTime = GetAuthenticationTime(principal);
        if (authTime is null)
        {
            return false;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        TimeSpan age = now - authTime.Value;
        if (age.TotalSeconds < -_maxFutureClockSkewSeconds)
        {
            return false;
        }

        return age <= maxAge;
    }

    /// <summary>
    /// Reads the <c>auth_time</c> claim (Unix epoch seconds) from <paramref name="principal"/>.
    /// </summary>
    public static DateTimeOffset? GetAuthenticationTime(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        string? rawAuthTime = principal.FindFirstValue(KernAuthDefaults.AuthenticationTimeClaimType);
        if (!long.TryParse(rawAuthTime, NumberStyles.Integer, CultureInfo.InvariantCulture, out long epochSeconds))
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(epochSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
