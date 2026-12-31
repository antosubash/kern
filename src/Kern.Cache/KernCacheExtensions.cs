using Kern.Cache.Stores;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Cache;

public static class KernCacheExtensions
{
    public static IServiceCollection AddKernCache(
        this IServiceCollection services,
        Action<KernCacheOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernCacheOptions options = new();
        configure?.Invoke(options);
        KernCacheValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddSingleton<IKernCacheStore>(sp =>
                new PostgresCacheStore(
                    connectionString,
                    options,
                    sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<IKernCacheStore>(sp =>
                new InMemoryCacheStore(
                    options,
                    sp.GetRequiredService<TimeProvider>()));
        }

        services.AddSingleton<IDistributedCache>(static sp =>
            sp.GetRequiredService<IKernCacheStore>());

        services.AddHybridCache(hybrid =>
        {
            hybrid.MaximumPayloadBytes = options.MaximumPayloadBytes;
            hybrid.MaximumKeyLength = options.MaximumKeyLength;
            hybrid.DefaultEntryOptions = new HybridCacheEntryOptions
            {
                Expiration = options.DefaultExpiration,
                LocalCacheExpiration = options.DefaultLocalCacheExpiration,
            };
            options.ConfigureHybridCache?.Invoke(hybrid);
        });

        if (options.EnableOutputCache)
        {
            services.AddOutputCache(outputCache =>
            {
                outputCache.MaximumBodySize = options.MaximumPayloadBytes;
                options.ConfigureOutputCache?.Invoke(outputCache);
            });
            services.Replace(ServiceDescriptor.Singleton<Microsoft.AspNetCore.OutputCaching.IOutputCacheStore, OutputCache.KernOutputCacheStore>());
        }

        return services;
    }
}
