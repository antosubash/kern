using Kern.Auth;
using Kern.Cache;
using Kern.RateLimiting;
using Kern.Realtime;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Kern.Redis;

public static class KernRedisExtensions
{
    public static IServiceCollection AddKernRedis(
        this IServiceCollection services,
        Action<KernRedisOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernRedisOptions options = new();
        configure?.Invoke(options);
        KernRedisValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton(options));

        RegisterConnectionMultiplexer(services, options);

        if (options.UseRealtime)
        {
            services.Replace(ServiceDescriptor.Singleton<IRealtimeBackplane>(sp =>
            {
                KernRealtimeOptions? realtimeOptions = sp.GetService<KernRealtimeOptions>();
                int maxPayloadBytes = realtimeOptions is null
                    ? options.MaxRealtimePayloadBytes
                    : Math.Min(options.MaxRealtimePayloadBytes, realtimeOptions.MaxPayloadBytes);

                return new RedisRealtimeBackplane(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    options.KeyPrefix,
                    maxPayloadBytes,
                    sp.GetRequiredService<ILogger<RedisRealtimeBackplane>>(),
                    ownsConnection: false);
            }));
        }

        if (options.UseCache)
        {
            services.Replace(ServiceDescriptor.Singleton<IKernCacheStore>(sp =>
            {
                KernCacheOptions cacheOptions = sp.GetService<KernCacheOptions>() ?? new KernCacheOptions();
                return new RedisCacheStore(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    cacheOptions,
                    sp.GetRequiredService<TimeProvider>(),
                    options.KeyPrefix,
                    useClientClock: options.UseClientClock,
                    ownsConnection: false);
            }));

            services.Replace(ServiceDescriptor.Singleton<IDistributedCache>(static sp =>
                sp.GetRequiredService<IKernCacheStore>()));
        }

        if (options.UseRateLimiting)
        {
            services.Replace(ServiceDescriptor.Singleton<IRateLimitStore>(sp =>
                new RedisRateLimitStore(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    sp.GetRequiredService<TimeProvider>(),
                    options.KeyPrefix,
                    useClientClock: options.UseClientClock,
                    ownsConnection: false)));
        }

        if (options.UseAuthSessions)
        {
            services.Replace(ServiceDescriptor.Singleton<IAuthSessionStore>(sp =>
                new RedisAuthSessionStore(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    sp.GetRequiredService<TimeProvider>(),
                    options.KeyPrefix,
                    useClientClock: options.UseClientClock,
                    ownsConnection: false)));
        }

        if (options.UseLocks)
        {
            services.Replace(ServiceDescriptor.Singleton<Kern.Core.Locks.ILockStore>(sp =>
                new RedisLockStore(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    sp.GetRequiredService<TimeProvider>(),
                    options.KeyPrefix,
                    useClientClock: options.UseClientClock,
                    ownsConnection: false)));

            services.TryAddSingleton<Kern.Core.Locks.IKernLock, Kern.Core.Locks.KernLockManager>();
        }

        if (options.UseIdempotency)
        {
            services.Replace(ServiceDescriptor.Singleton<Kern.Core.Idempotency.IIdempotencyStore>(sp =>
                new RedisIdempotencyStore(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    sp.GetRequiredService<TimeProvider>(),
                    options.KeyPrefix,
                    useClientClock: options.UseClientClock,
                    ownsConnection: false)));
        }

        if (options.UseMaintenance)
        {
            services.Replace(ServiceDescriptor.Singleton<Kern.Core.Maintenance.IMaintenanceStore>(sp =>
                new RedisMaintenanceStore(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    sp.GetRequiredService<TimeProvider>(),
                    options.KeyPrefix,
                    useClientClock: options.UseClientClock,
                    ownsConnection: false)));
        }

        if (options.UseQueue)
        {
            services.Replace(ServiceDescriptor.Singleton<Kern.Jobs.IQueueDriver>(sp =>
                new RedisQueueDriver(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    sp.GetRequiredService<TimeProvider>(),
                    options.KeyPrefix,
                    useClientClock: options.UseClientClock,
                    ownsConnection: false)));
        }

        if (options.RegisterHealthCheck)
        {
            services.AddHealthChecks()
                .AddCheck<KernRedisHealthCheck>("kern_redis", tags: [Kern.Core.Health.KernHealthTags.Ready]);
        }

        return services;
    }

    private static void RegisterConnectionMultiplexer(IServiceCollection services, KernRedisOptions options)
    {
        if (options.ConnectionMultiplexer is not null)
        {
            // Instance registration leaves disposal responsibility with the caller.
            services.Replace(ServiceDescriptor.Singleton(options.ConnectionMultiplexer));
            return;
        }

        if (options.ConnectionMultiplexerFactory is not null)
        {
            Func<IServiceProvider, IConnectionMultiplexer> factory = options.ConnectionMultiplexerFactory;
            services.Replace(ServiceDescriptor.Singleton(factory));
            return;
        }

        ConfigurationOptions configuration = KernRedisValidator.ParseAndValidateConnectionString(
            options.ConnectionString,
            nameof(options));

        services.Replace(ServiceDescriptor.Singleton<IConnectionMultiplexer>(
            _ => ConnectionMultiplexer.Connect(configuration)));
    }
}
