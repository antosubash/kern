using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Caching.Hybrid;

namespace Kern.Cache;

public sealed class KernCacheOptions
{
    public string? PostgresConnectionString { get; set; }

    public TimeSpan DefaultExpiration { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan DefaultLocalCacheExpiration { get; set; } = TimeSpan.FromSeconds(5);

    public long MaximumPayloadBytes { get; set; } = 1024 * 1024;

    public int MaximumKeyLength { get; set; } = 512;

    public string? KeyPrefix { get; set; }

    public Action<HybridCacheOptions>? ConfigureHybridCache { get; set; }

    public bool EnableOutputCache { get; set; } = true;

    public Action<OutputCacheOptions>? ConfigureOutputCache { get; set; }
}
