using Kern.Core.Features;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.FeatureManagement;
using Microsoft.FeatureManagement.FeatureFilters;

namespace Kern.Data.Features;

public static class KernFeatureFlagsExtensions
{
    public static IServiceCollection AddKernFeatureFlags(
        this IServiceCollection services,
        Action<KernFeatureFlagsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernFeatureFlagsOptions options = new();
        configure?.Invoke(options);
        KernFeatureFlagsValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddHttpContextAccessor();
        services.AddHybridCache();

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddSingleton<IFeatureFlagStore>(sp =>
                new PostgresFeatureFlagStore(
                    connectionString,
                    sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<IFeatureFlagStore>(static sp =>
                new InMemoryFeatureFlagStore(sp.GetRequiredService<TimeProvider>()));
        }

        services.AddSingleton<KernFeatureDefinitionProvider>(static sp =>
            new KernFeatureDefinitionProvider(
                sp.GetRequiredService<IFeatureFlagStore>(),
                sp.GetRequiredService<HybridCache>(),
                sp.GetRequiredService<KernFeatureFlagsOptions>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IFeatureDefinitionProvider>(static sp =>
            sp.GetRequiredService<KernFeatureDefinitionProvider>());

        services.AddFeatureManagement()
            .WithTargeting<KernTargetingContextAccessor>()
            .AddFeatureFilter<ContextualTargetingFilter>()
            .AddFeatureFilter<PercentageFilter>();

        return services;
    }
}
