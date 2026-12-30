using Kern.Core;
using Kern.Core.Locks;
using Kern.Core.Locks.Commands;

namespace Kern.Data.Locks;

/// <summary>
/// Installs multi-node distributed locks (<see cref="IKernLock"/>) backed by PostgreSQL
/// (<see cref="PostgresLockStore"/>) or <see cref="InMemoryLockStore"/> for local dev/tests,
/// along with <c>lock:list</c> and <c>lock:release</c> CLI commands.
/// </summary>
public sealed class KernLocksPackage : IKernPackage
{
    private readonly Action<KernLocksOptions>? _configure;

    public KernLocksPackage(Action<KernLocksOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernLocksOptions options = new();
            _configure?.Invoke(options);
            KernLocksValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernLocks(_configure));
        app.Commands(
            new LockListCommand(),
            new LockReleaseCommand());
    }
}
