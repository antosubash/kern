using Kern.Cache.Commands;
using Kern.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Cache;

/// <summary>
/// Installs distributed caching (<see cref="IKernCacheStore"/>, <c>IDistributedCache</c>,
/// <c>HybridCache</c>, and multi-node ASP.NET Core <c>OutputCache</c>) along with cache
/// maintenance CLI commands as a single <see cref="IKernPackage"/>.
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
        app.ConfigureMiddleware(static webApp =>
        {
            KernCacheOptions? options = webApp.Services.GetService<KernCacheOptions>();
            if (options is { EnableOutputCache: true })
            {
                webApp.UseOutputCache();
            }
        });

        app.Commands(
            new CacheStatsCommand(),
            new CachePruneCommand(),
            new CacheClearCommand(),
            new CacheEvictCommand());
    }
}
