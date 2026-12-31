using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data.Seeding;

public static class KernSeedingExtensions
{
    public static IServiceCollection AddKernSeeders(
        this IServiceCollection services,
        Action<KernSeederOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernSeederOptions options = new();
        configure?.Invoke(options);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IKernSeederRunner, KernSeederRunner>();

        foreach (Type seederType in options.SeederTypes)
        {
            services.TryAddScoped(seederType);
            services.AddScoped(typeof(IKernSeeder), seederType);
        }

        return services;
    }
}

/// <summary>
/// Installs explicit, environment-gated database seeders (<see cref="IKernSeeder"/>,
/// <see cref="IKernSeederRunner"/>) and the <c>db:seed</c> CLI command.
/// </summary>
public sealed class KernSeedingPackage : IKernPackage
{
    private readonly Action<KernSeederOptions>? _configure;

    public KernSeedingPackage(Action<KernSeederOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.ConfigureServices(services => services.AddKernSeeders(_configure));
        app.Commands(new DbSeedCommand());
    }
}
