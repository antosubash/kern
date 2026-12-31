using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.FeatureManagement.FeatureFilters;

namespace Kern.Core.Features;

/// <summary>
/// Resolves <see cref="TargetingContext"/> from the current <see cref="HttpContext.User"/> using
/// the opaque <see cref="ClaimTypes.NameIdentifier"/> (never email) and <see cref="ClaimTypes.Role"/> claims.
/// </summary>
public sealed class KernTargetingContextAccessor : ITargetingContextAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public KernTargetingContextAccessor(IHttpContextAccessor httpContextAccessor)
    {
        ArgumentNullException.ThrowIfNull(httpContextAccessor);
        _httpContextAccessor = httpContextAccessor;
    }

    public ValueTask<TargetingContext> GetContextAsync()
    {
        ClaimsPrincipal? user = _httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return ValueTask.FromResult(new TargetingContext
            {
                UserId = string.Empty,
                Groups = [],
            });
        }

        string userId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        string[] groups =
        [
            .. user.FindAll(ClaimTypes.Role)
                .Select(static claim => claim.Value)
                .Where(static role => !string.IsNullOrWhiteSpace(role))
                .Distinct(StringComparer.Ordinal),
        ];

        return ValueTask.FromResult(new TargetingContext
        {
            UserId = userId,
            Groups = groups,
        });
    }
}
