using Microsoft.Extensions.Caching.Distributed;

namespace Kern.Cache;

/// <summary>
/// Backing distributed cache store managed by <c>Kern.Cache</c>.
/// Exposes lifecycle, inspection, and maintenance operations beyond <see cref="IDistributedCache"/>
/// while remaining multi-node safe and free of key/value leakage in telemetry or errors.
/// </summary>
public interface IKernCacheStore : IDistributedCache
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);

    Task<int> ClearAsync(CancellationToken cancellationToken = default);

    Task<long> CountActiveAsync(CancellationToken cancellationToken = default);
}
