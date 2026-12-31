using Microsoft.Extensions.Hosting;

namespace Kern.Core.Permissions;

/// <summary>
/// Idempotently syncs startup-declared system roles into <see cref="IPermissionStore"/> when the host starts.
/// </summary>
internal sealed class KernPermissionSyncHostedService : IHostedService
{
    private readonly IKernPermissionManager _manager;
    private readonly KernPermissionsOptions _options;

    public KernPermissionSyncHostedService(
        IKernPermissionManager manager,
        KernPermissionsOptions options)
    {
        _manager = manager;
        _options = options;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.SyncDeclaredRolesOnStartup || _options.DeclaredRoles.Count == 0)
        {
            return;
        }

        await _manager.SyncDeclaredRolesAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
