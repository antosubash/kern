using Kern.Core;

namespace Kern.Redis;

/// <summary>
/// Replaces Kern's default backplane drivers for Realtime, Cache, Rate Limiting, Auth sessions,
/// Distributed Locks, and HTTP Idempotency with Redis-backed multi-node drivers and registers a redacted <c>kern_redis</c> health check.
/// Service replacement runs in <c>OnAfterRegister</c> so registration order relative to subsystem
/// packages does not matter.
/// </summary>
public sealed class KernRedisPackage : IKernPackage
{
    private readonly Action<KernRedisOptions>? _configure;

    public KernRedisPackage(Action<KernRedisOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(registrar =>
        {
            KernRedisOptions options = new();
            _configure?.Invoke(options);
            KernRedisValidator.Validate(options);

            // Append after all packages and Options.Register have queued their ConfigureServices callbacks
            // so Redis drivers always win regardless of package registration order.
            registrar.ConfigureServices(services => services.AddKernRedis(_configure));
        });
    }
}
