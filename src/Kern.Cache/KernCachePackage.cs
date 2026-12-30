using Kern.Cache.Commands;
using Kern.Core;

namespace Kern.Cache;

/// <summary>
/// Installs distributed caching (<see cref="IKernCacheStore"/>, <c>IDistributedCache</c>,
/// and <c>HybridCache</c>) along with cache maintenance CLI commands as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernCachePackage : IKernPackage
{
    private readonly Action<KernCacheOptions>? _configure;

    public KernCachePackage(Action<KernCacheOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernCacheOptions options = new();
            _configure?.Invoke(options);
            KernCacheValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernCache(_configure));

        app.Commands(
            new CacheStatsCommand(),
            new CachePruneCommand(),
            new CacheClearCommand());
    }
}
