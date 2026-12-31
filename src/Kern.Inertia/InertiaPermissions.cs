using Kern.Core;
using Kern.Core.Permissions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Inertia;

/// <summary>
/// Exposes the current authenticated user's effective declared permissions to Inertia pages.
/// Never exposes other users' permissions or internal role structures (Rule 14).
/// </summary>
public static class InertiaPermissions
{
    /// <summary>
    /// Returns the sorted canonical permission keys currently granted to <see cref="HttpContext.User"/>.
    /// Returns an empty list for anonymous requests or when permissions are not registered.
    /// </summary>
    public static async Task<IReadOnlyList<string>> GetEffectiveAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        cancellationToken.ThrowIfCancellationRequested();

        IKernPermissionEvaluator? evaluator = httpContext.RequestServices.GetService<IKernPermissionEvaluator>();
        if (evaluator is null || httpContext.User.Identity?.IsAuthenticated != true)
        {
            return [];
        }

        IReadOnlySet<KernPermission> effective = await evaluator.GetEffectiveAsync(httpContext.User, cancellationToken);
        if (effective.Count == 0)
        {
            return [];
        }

        string[] sorted = [.. effective.Select(static p => p.Name).Order(StringComparer.Ordinal)];
        return sorted;
    }

    /// <summary>
    /// Shares the current user's effective declared permissions with every Inertia page under <paramref name="propName"/>.
    /// </summary>
    public static KernPackageRegistrar SharePermissions(
        this KernPackageRegistrar app,
        string propName = "permissions")
    {
        ArgumentNullException.ThrowIfNull(app);

        if (string.IsNullOrWhiteSpace(propName))
        {
            app.AddProblem("SharePermissions propName must not be blank.");
            return app;
        }

        return app.ShareInertiaProps(async (httpContext, cancellationToken) =>
        {
            IReadOnlyList<string> effective = await GetEffectiveAsync(httpContext, cancellationToken);
            return new InertiaProps
            {
                [propName] = effective,
            };
        });
    }
}
