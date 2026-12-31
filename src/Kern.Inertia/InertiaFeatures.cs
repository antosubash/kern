using Kern.Core;
using Kern.Core.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FeatureManagement;

namespace Kern.Inertia;

/// <summary>
/// Exposes evaluated multi-node feature flags cleanly to Inertia pages.
/// </summary>
public static class InertiaFeatures
{
    /// <summary>
    /// Evaluates every declared feature flag against the current request context and returns
    /// the sorted list of enabled flag names.
    /// </summary>
    public static async Task<IReadOnlyList<string>> GetEnabledAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        cancellationToken.ThrowIfCancellationRequested();

        KernFeatureFlagsOptions? options = httpContext.RequestServices.GetService<KernFeatureFlagsOptions>();
        IFeatureManager? featureManager = httpContext.RequestServices.GetService<IFeatureManager>();
        if (options is null || featureManager is null || options.DeclaredFlags.Count == 0)
        {
            return [];
        }

        List<string> enabled = [];
        foreach (string flagName in options.DeclaredFlags.Keys.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await featureManager.IsEnabledAsync(flagName))
            {
                enabled.Add(flagName);
            }
        }

        return enabled;
    }

    /// <summary>
    /// Evaluates every declared feature flag against the current request context and returns
    /// a deterministic map of flag names to enabled state.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, bool>> GetStatesAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        cancellationToken.ThrowIfCancellationRequested();

        KernFeatureFlagsOptions? options = httpContext.RequestServices.GetService<KernFeatureFlagsOptions>();
        IFeatureManager? featureManager = httpContext.RequestServices.GetService<IFeatureManager>();
        if (options is null || featureManager is null || options.DeclaredFlags.Count == 0)
        {
            return new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        Dictionary<string, bool> states = new(options.DeclaredFlags.Count, StringComparer.Ordinal);
        foreach (string flagName in options.DeclaredFlags.Keys.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            states[flagName] = await featureManager.IsEnabledAsync(flagName);
        }

        return states;
    }

    /// <summary>
    /// Shares the current request's enabled feature flags with every Inertia page under <paramref name="propName"/>.
    /// </summary>
    public static KernPackageRegistrar ShareFeatureFlags(
        this KernPackageRegistrar app,
        string propName = "features")
    {
        ArgumentNullException.ThrowIfNull(app);

        if (string.IsNullOrWhiteSpace(propName))
        {
            app.AddProblem("ShareFeatureFlags propName must not be blank.");
            return app;
        }

        return app.ShareInertiaProps(async (httpContext, cancellationToken) =>
        {
            IReadOnlyList<string> enabled = await GetEnabledAsync(httpContext, cancellationToken);
            return new InertiaProps
            {
                [propName] = enabled,
            };
        });
    }
}
