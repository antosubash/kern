using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Events;

/// <summary>
/// Installs Kern domain events (<see cref="IKernEventDispatcher"/>, <see cref="KernEventRegistry"/>,
/// and the <c>event:list</c> CLI command) as a single <see cref="IKernPackage"/>.
/// Other packages can contribute listeners via <see cref="KernEventsRegistrarExtensions.Events"/>.
/// </summary>
public sealed class KernEventsPackage : IKernPackage
{
    private readonly Action<KernEventsOptions>? _configure;

    public KernEventsPackage(Action<KernEventsOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernEventsPackageBuilder packageBuilder = app.Builder<KernEventsPackageBuilder>();
        packageBuilder.IsPackageInstalled = true;

        app.OnAfterRegister(_ =>
        {
            KernEventsOptions options = BuildOptions(packageBuilder);
            KernEventsValidator.Validate(options);
        });

        app.ConfigureServices(services =>
        {
            KernEventsOptions options = BuildOptions(packageBuilder);
            KernEventsValidator.Validate(options);

            KernEventRegistry registry = new(options.Listeners);
            services.AddSingleton(options);
            services.AddSingleton(registry);

            foreach (Type serviceType in options.ServiceTypes)
            {
                services.TryAddScoped(serviceType);
            }

            services.TryAddScoped<IKernEventDispatcher, KernEventDispatcher>();
        });

        app.Commands(new EventListCommand());
    }

    private KernEventsOptions BuildOptions(KernEventsPackageBuilder packageBuilder)
    {
        KernEventsOptions options = new();

        options.CurrentSource = KernEventListenerSource.Package;
        foreach (Action<KernEventsOptions> contributor in packageBuilder.Contributors)
        {
            contributor(options);
        }

        options.CurrentSource = KernEventListenerSource.Application;
        _configure?.Invoke(options);

        return options;
    }
}

public sealed class KernEventsPackageBuilder
{
    private readonly List<Action<KernEventsOptions>> _contributors = [];

    internal bool IsPackageInstalled { get; set; }

    internal bool HasInstalledCheck { get; set; }

    internal IReadOnlyList<Action<KernEventsOptions>> Contributors => _contributors;

    public void Add(Action<KernEventsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _contributors.Add(configure);
    }
}

public static class KernEventsRegistrarExtensions
{
    public static KernPackageRegistrar Events(this KernPackageRegistrar app, Action<KernEventsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(app);

        if (configure is null)
        {
            app.AddProblem("Events configuration callback must not be null.");
            return app;
        }

        KernEventsPackageBuilder builder = app.Builder<KernEventsPackageBuilder>();
        builder.Add(configure);

        if (!builder.HasInstalledCheck)
        {
            builder.HasInstalledCheck = true;
            app.OnAfterRegister(registrar =>
            {
                if (!builder.IsPackageInstalled)
                {
                    registrar.AddProblem(
                        "Event listeners were registered via registrar.Events(...), but KernEventsPackage is not installed in Options.Packages.");
                }
            });
        }

        return app;
    }
}
