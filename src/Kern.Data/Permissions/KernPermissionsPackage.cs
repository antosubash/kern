using Kern.Core;
using Kern.Core.Permissions;
using Kern.Core.Permissions.Commands;

namespace Kern.Data.Permissions;

/// <summary>
/// Installs multi-node strongly-typed roles and permissions backed by PostgreSQL
/// (<see cref="PostgresPermissionStore"/>) or <see cref="InMemoryPermissionStore"/>,
/// along with <c>permissions:list</c>, <c>permissions:roles</c>, <c>permissions:grant</c>,
/// and <c>permissions:revoke</c> CLI commands.
/// </summary>
public sealed class KernPermissionsPackage : IKernPackage
{
    private readonly Action<KernPermissionsOptions>? _configure;

    public KernPermissionsPackage(Action<KernPermissionsOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernPermissionsOptions options = new();
            _configure?.Invoke(options);
            KernPermissionsValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernPermissions(_configure));
        app.Commands(
            new PermissionsListCommand(),
            new PermissionsRolesCommand(),
            new PermissionsGrantCommand(),
            new PermissionsRevokeCommand());
    }
}
