using Kern.Core;
using Kern.Core.Maintenance;
using Kern.Core.Maintenance.Commands;
using Microsoft.AspNetCore.Builder;

namespace Kern.Data.Maintenance;

/// <summary>
/// Installs cluster-wide maintenance mode (<see cref="IKernMaintenanceService"/>,
/// <see cref="KernMaintenanceMiddleware"/>, <c>app:down</c>, and <c>app:up</c>) backed by
/// PostgreSQL (<see cref="PostgresMaintenanceStore"/>) or <see cref="InMemoryMaintenanceStore"/>.
/// Register after <c>KernAuthPackage</c> when using <see cref="KernMaintenanceOptions.BypassAuthorizationPolicy"/>.
/// </summary>
public sealed class KernMaintenancePackage : IKernPackage
{
    private readonly Action<KernMaintenanceOptions>? _configure;

    public KernMaintenancePackage(Action<KernMaintenanceOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernMaintenanceOptions options = new();
            _configure?.Invoke(options);
            KernMaintenanceValidation.ValidateOptions(options);
        });

        app.ConfigureServices(services => services.AddKernMaintenance(_configure));
        app.ConfigureMiddleware(static webApp => webApp.UseMiddleware<KernMaintenanceMiddleware>());
        app.Commands(
            new AppDownCommand(),
            new AppUpCommand());
    }
}
