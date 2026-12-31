using Kern.Core.Maintenance;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data.Maintenance;

public static class KernMaintenanceExtensions
{
    public static IServiceCollection AddKernMaintenance(
        this IServiceCollection services,
        Action<KernMaintenanceOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernMaintenanceOptions options = new();
        configure?.Invoke(options);
        KernMaintenanceValidation.ValidateOptions(options);

        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton(options));

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.Replace(ServiceDescriptor.Singleton<IMaintenanceStore>(sp =>
                new PostgresMaintenanceStore(
                    connectionString,
                    sp.GetRequiredService<TimeProvider>())));
        }
        else
        {
            services.TryAddSingleton<IMaintenanceStore>(static sp =>
                new InMemoryMaintenanceStore(sp.GetRequiredService<TimeProvider>()));
        }

        services.TryAddSingleton<IKernMaintenanceService, KernMaintenanceService>();
        return services;
    }
}
