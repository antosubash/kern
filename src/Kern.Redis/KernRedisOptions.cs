using StackExchange.Redis;

namespace Kern.Redis;

/// <summary>
/// Configuration options for <see cref="KernRedisPackage"/> and <see cref="KernRedisExtensions.AddKernRedis"/>.
/// </summary>
public sealed class KernRedisOptions
{
    /// <summary>
    /// Redis configuration string in <c>StackExchange.Redis</c> format (for example, <c>localhost:6379,password=...</c>).
    /// Required when neither <see cref="ConnectionMultiplexer"/> nor <see cref="ConnectionMultiplexerFactory"/> is provided.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// Namespace prefix applied to all Redis keys and Pub/Sub channels created by <c>Kern.Redis</c>.
    /// </summary>
    public string KeyPrefix { get; set; } = "kern";

    /// <summary>
    /// When <c>true</c>, replaces <c>IRealtimeBackplane</c> with <c>RedisRealtimeBackplane</c>.
    /// </summary>
    public bool UseRealtime { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, replaces <c>IKernCacheStore</c> and <c>IDistributedCache</c> with a shared <c>RedisCacheStore</c>.
    /// </summary>
    public bool UseCache { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, replaces <c>IRateLimitStore</c> with <c>RedisRateLimitStore</c>.
    /// </summary>
    public bool UseRateLimiting { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, replaces <c>IAuthSessionStore</c> with <c>RedisAuthSessionStore</c>.
    /// </summary>
    public bool UseAuthSessions { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, replaces <c>ILockStore</c> with <c>RedisLockStore</c>.
    /// </summary>
    public bool UseLocks { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, replaces <c>IIdempotencyStore</c> with <c>RedisIdempotencyStore</c>.
    /// </summary>
    public bool UseIdempotency { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, replaces <c>IMaintenanceStore</c> with <c>RedisMaintenanceStore</c>.
    /// </summary>
    public bool UseMaintenance { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, replaces <c>IQueueDriver</c> with <c>RedisQueueDriver</c>.
    /// Defaults to <c>false</c> so durable PostgreSQL queues remain the default unless explicitly opted in.
    /// </summary>
    public bool UseQueue { get; set; }

    /// <summary>
    /// Maximum UTF-8 byte length of a serialized realtime envelope published via Redis Pub/Sub.
    /// </summary>
    public int MaxRealtimePayloadBytes { get; set; } = 7_000;

    /// <summary>
    /// When <c>true</c>, registers the redacted <c>kern_redis</c> <c>PING</c> health check.
    /// </summary>
    public bool RegisterHealthCheck { get; set; } = true;

    /// <summary>
    /// Optional caller-owned <see cref="IConnectionMultiplexer"/>. When provided, DI will not dispose it.
    /// </summary>
    public IConnectionMultiplexer? ConnectionMultiplexer { get; set; }

    /// <summary>
    /// Optional factory that creates a DI-owned <see cref="IConnectionMultiplexer"/>.
    /// </summary>
    public Func<IServiceProvider, IConnectionMultiplexer>? ConnectionMultiplexerFactory { get; set; }

    /// <summary>
    /// Internal test hook to evaluate expirations and windows against the injected <see cref="TimeProvider"/>
    /// instead of Redis server <c>TIME</c>.
    /// </summary>
    internal bool UseClientClock { get; set; }
}
