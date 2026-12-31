using Kern.Core.Permissions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data.Permissions;

public static class KernPermissionsExtensions
{
    /// <summary>
    /// Registers multi-node permissions backed by <see cref="PostgresPermissionStore"/> when
    /// <see cref="KernPermissionsOptions.PostgresConnectionString"/> is configured, or
    /// <see cref="InMemoryPermissionStore"/> for local development and tests.
    /// </summary>
    public static IServiceCollection AddKernPermissions(
        this IServiceCollection services,
        Action<KernPermissionsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernPermissionsOptions options = new();
        configure?.Invoke(options);
        KernPermissionsValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddSingleton<IPermissionStore>(sp =>
                new PostgresPermissionStore(
                    connectionString,
                    sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<IPermissionStore>(static sp =>
                new InMemoryPermissionStore(sp.GetRequiredService<TimeProvider>()));
        }

        return services.AddKernCorePermissions(options);
    }
}
