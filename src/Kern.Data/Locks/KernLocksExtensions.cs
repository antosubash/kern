using Kern.Core.Locks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data.Locks;

public static class KernLocksExtensions
{
    public static IServiceCollection AddKernLocks(
        this IServiceCollection services,
        Action<KernLocksOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernLocksOptions options = new();
        configure?.Invoke(options);
        KernLocksValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddSingleton<ILockStore>(sp =>
                new PostgresLockStore(
                    connectionString,
                    sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<ILockStore>(static sp =>
                new InMemoryLockStore(sp.GetRequiredService<TimeProvider>()));
        }

        services.TryAddSingleton<IKernLock, KernLockManager>();
        return services;
    }
}
