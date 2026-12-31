using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FeatureManagement;

namespace Kern.Core.Features;

/// <summary>
/// Endpoint metadata recording a required feature flag checked by <see cref="KernFeatureFlagsStartupValidator"/>.
/// </summary>
public sealed record FeatureRequirementMetadata(string FeatureName);

public static class KernFeatureEndpointExtensions
{
    /// <summary>
    /// Gates a Minimal API endpoint or route group behind a declared feature flag.
    /// Returns HTTP 404 when the flag is disabled and fails startup validation if the flag is undeclared.
    /// </summary>
    public static TBuilder RequireFeature<TBuilder>(this TBuilder builder, string featureName)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.WithMetadata(new FeatureRequirementMetadata(featureName));
        builder.AddEndpointFilter(async (invocationContext, next) =>
        {
            IFeatureManager? featureManager =
                invocationContext.HttpContext.RequestServices.GetService<IFeatureManager>();
            if (featureManager is null || !await featureManager.IsEnabledAsync(featureName))
            {
                return TypedResults.NotFound();
            }

            return await next(invocationContext);
        });

        return builder;
    }
}
