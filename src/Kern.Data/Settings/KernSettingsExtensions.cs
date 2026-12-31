using Kern.Core.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data.Settings;

public static class KernSettingsExtensions
{
    /// <summary>
    /// Registers multi-node settings backed by <see cref="PostgresSettingStore"/> when
    /// <see cref="KernSettingsOptions.PostgresConnectionString"/> is configured, or
    /// <see cref="InMemorySettingStore"/> for local development and tests.
    /// </summary>
    public static IServiceCollection AddKernSettings(
        this IServiceCollection services,
        Action<KernSettingsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernSettingsOptions options = new();
        configure?.Invoke(options);
        KernSettingsValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddSingleton<ISettingStore>(sp =>
                new PostgresSettingStore(
                    connectionString,
                    sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<ISettingStore>(static sp =>
                new InMemorySettingStore(sp.GetRequiredService<TimeProvider>()));
        }

        return services.AddKernCoreSettings(options);
    }
}
