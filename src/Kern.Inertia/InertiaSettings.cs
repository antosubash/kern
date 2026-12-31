using System.Security.Claims;
using Kern.Core;
using Kern.Core.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Inertia;

/// <summary>
/// Exposes declared <c>isPublic: true</c> non-secret runtime settings to Inertia pages (Rule 14).
/// </summary>
public static class InertiaSettings
{
    /// <summary>
    /// Evaluates all public non-secret settings for the current request (resolving user overrides
    /// when authenticated) and returns a deterministic key/value map.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, object?>> GetPublicAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        cancellationToken.ThrowIfCancellationRequested();

        IKernSettings? settings = httpContext.RequestServices.GetService<IKernSettings>();
        if (settings is null)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        string? userId = httpContext.User.Identity?.IsAuthenticated == true
            ? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            : null;

        return await settings.GetPublicValuesAsync(userId, cancellationToken);
    }

    /// <summary>
    /// Shares declared public non-secret settings with every Inertia page under <paramref name="propName"/>.
    /// </summary>
    public static KernPackageRegistrar SharePublicSettings(
        this KernPackageRegistrar app,
        string propName = "settings")
    {
        ArgumentNullException.ThrowIfNull(app);

        if (string.IsNullOrWhiteSpace(propName))
        {
            app.AddProblem("SharePublicSettings propName must not be blank.");
            return app;
        }

        return app.ShareInertiaProps(async (httpContext, cancellationToken) =>
        {
            IReadOnlyDictionary<string, object?> values = await GetPublicAsync(httpContext, cancellationToken);
            return new InertiaProps
            {
                [propName] = values,
            };
        });
    }
}
