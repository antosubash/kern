using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Settings;

/// <summary>
/// Core DI registration extensions for multi-node settings.
/// </summary>
public static class KernCoreSettingsExtensions
{
    public static IServiceCollection AddKernCoreSettings(
        this IServiceCollection services,
        Action<KernSettingsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernSettingsOptions options = new();
        configure?.Invoke(options);

        IReadOnlyList<string> errors = options.CollectValidationErrors();
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }

        return services.AddKernCoreSettings(options);
    }

    public static IServiceCollection AddKernCoreSettings(
        this IServiceCollection services,
        KernSettingsOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddDataProtection();
        services.AddHybridCache();

        services.TryAddSingleton(options);
        services.TryAddSingleton<ISettingStore>(static sp =>
            new InMemorySettingStore(sp.GetService<TimeProvider>()));
        services.TryAddSingleton<KernSettingsService>();
        services.TryAddSingleton<IKernSettings>(static sp =>
            sp.GetRequiredService<KernSettingsService>());

        return services;
    }
}
