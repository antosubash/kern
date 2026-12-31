using Kern.Core;

namespace Kern.Realtime;

/// <summary>
/// Installs SignalR realtime hubs, the multi-node backplane, and channel authorization as a single <see cref="IKernPackage"/>.
/// Other packages can contribute channels via <see cref="KernRealtimeRegistrarExtensions.Realtime"/>.
/// </summary>
public sealed class KernRealtimePackage : IKernPackage
{
    private readonly Action<KernRealtimeOptions>? _configure;

    public KernRealtimePackage(Action<KernRealtimeOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernRealtimePackageBuilder packageBuilder = app.Builder<KernRealtimePackageBuilder>();
        packageBuilder.IsPackageInstalled = true;

        app.OnAfterRegister(_ =>
        {
            KernRealtimeOptions options = new();
            _configure?.Invoke(options);

            foreach (Action<KernRealtimeOptions> contributor in packageBuilder.Contributors)
            {
                contributor(options);
            }

            KernRealtimeValidator.Validate(options);
        });

        bool runsWeb = app.Role.RunsWeb();

        app.ConfigureServices(services => services.AddKernRealtimeCore(
            options =>
            {
                _configure?.Invoke(options);

                foreach (Action<KernRealtimeOptions> contributor in packageBuilder.Contributors)
                {
                    contributor(options);
                }
            },
            enableBridgeService: runsWeb));

        if (runsWeb)
        {
            app.ConfigureMiddleware(static webApp => webApp.MapKernRealtime());
        }
    }
}

public sealed class KernRealtimePackageBuilder
{
    private readonly List<Action<KernRealtimeOptions>> _contributors = [];

    internal bool IsPackageInstalled { get; set; }

    internal bool HasInstalledCheck { get; set; }

    internal IReadOnlyList<Action<KernRealtimeOptions>> Contributors => _contributors;

    public void Add(Action<KernRealtimeOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _contributors.Add(configure);
    }
}

public static class KernRealtimeRegistrarExtensions
{
    public static KernPackageRegistrar Realtime(
        this KernPackageRegistrar app,
        Action<KernRealtimeOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(app);

        if (configure is null)
        {
            app.AddProblem("Realtime configuration callback must not be null.");
            return app;
        }

        KernRealtimePackageBuilder builder = app.Builder<KernRealtimePackageBuilder>();
        builder.Add(configure);

        if (!builder.HasInstalledCheck)
        {
            builder.HasInstalledCheck = true;
            app.OnAfterRegister(registrar =>
            {
                if (!builder.IsPackageInstalled)
                {
                    registrar.AddProblem(
                        "Realtime channels were registered via registrar.Realtime(...), but KernRealtimePackage is not installed in Options.Packages.");
                }
            });
        }

        return app;
    }
}
