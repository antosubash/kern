# Redis Backplane Drivers (`Kern.Redis`)

`Kern.Redis` provides optional, high-throughput Redis drivers for Kern's pluggable multi-node subsystems:

- **Realtime:** `RedisRealtimeBackplane : IRealtimeBackplane` (Redis Pub/Sub fanout with automatic reconnect via `StackExchange.Redis`, envelope validation, and UTF-8 payload byte-size guards)
- **Cache:** `RedisCacheStore : IKernCacheStore` (hash + expiry ZSET + atomic Lua scripts backing `HybridCache` L2 using Redis server `TIME`, with native synchronous `IDatabase` methods for synchronous `IDistributedCache` calls)
- **Rate Limiting:** `RedisRateLimitStore : IRateLimitStore` (atomic fixed-window Lua scripts using Redis server `TIME`, SHA-256 hashed Redis keyspace identifiers, and partition reset indexes)
- **Auth Sessions:** `RedisAuthSessionStore : IAuthSessionStore` (TTL-bound hashed session entries with SHA-256 key-hash lookups and per-user/global revocation index ZSETs)
- **Distributed Locks:** `RedisLockStore : ILockStore` (atomic Lua scripts using Redis server `TIME`, persistent `INCR` fencing counters with no TTL, Cluster-safe `{prefix:lock}` hash tag, and SHA-256 hashed keys/values)

PostgreSQL remains Kern's zero-extra-infrastructure default. Add `Kern.Redis` when a cluster outgrows PostgreSQL `LISTEN`/`NOTIFY` throughput or wants to offload hot cache, rate-limit, session, and lock lookups to Redis.

## Package & Wiring in `Bootstrap/AppOptions.cs`

Install `Kern.Redis` and add `KernRedisPackage` to `options.Packages`:

```csharp
using Kern.Auth;
using Kern.Cache;
using Kern.Core;
using Kern.RateLimiting;
using Kern.Realtime;
using Kern.Redis;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
string? redisUrl = Environment.GetEnvironmentVariable("REDIS_URL");

KernOptions options = new()
{
    AppName = "MyApp",
    Packages =
    {
        new KernRealtimePackage(realtime =>
        {
            realtime.PostgresConnectionString = databaseUrl;
            realtime.AddPublicChannel("announcements");
        }),
        new KernCachePackage(cache =>
        {
            cache.PostgresConnectionString = databaseUrl;
        }),
        new KernAuthPackage(auth =>
        {
            auth.PostgresConnectionString = databaseUrl;
        }),
        new KernRateLimitingPackage(limits =>
        {
            limits.PostgresConnectionString = databaseUrl;
            limits.AddFixedWindow("api", permitLimit: 120, window: TimeSpan.FromMinutes(1));
        }),
        new KernRedisPackage(redis =>
        {
            redis.ConnectionString = redisUrl;
            redis.KeyPrefix = "myapp";
            // Opt out of any individual driver if desired:
            // redis.UseAuthSessions = false;
        }),
    },
};
```

`KernRedisPackage` schedules driver replacement inside `OnAfterRegister`, so **registration order relative to subsystem packages does not matter**. Both `IKernCacheStore` and `IDistributedCache` resolve to the same shared `RedisCacheStore` singleton instance.

## Configuration (`KernRedisOptions`)

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | `null` | `StackExchange.Redis` configuration string (required unless `ConnectionMultiplexer` or `ConnectionMultiplexerFactory` is supplied). Validated without echoing raw hosts or passwords. |
| `KeyPrefix` | `"kern"` | Lowercase namespace prefix (`^[a-z][a-z0-9:._-]*$`, max 64 chars, no trailing `:` or `::`) isolating keys and Pub/Sub channels. |
| `UseRealtime` | `true` | Replaces `IRealtimeBackplane` with `RedisRealtimeBackplane`. |
| `UseCache` | `true` | Replaces `IKernCacheStore` and `IDistributedCache` with `RedisCacheStore`. |
| `UseRateLimiting` | `true` | Replaces `IRateLimitStore` with `RedisRateLimitStore`. |
| `UseAuthSessions` | `true` | Replaces `IAuthSessionStore` with `RedisAuthSessionStore`. |
| `UseLocks` | `true` | Replaces `ILockStore` with `RedisLockStore` (and registers `IKernLock` if not already registered). |
| `UseIdempotency` | `true` | Replaces `IIdempotencyStore` with `RedisIdempotencyStore`. |
| `MaxRealtimePayloadBytes` | `7000` | Maximum UTF-8 byte length of serialized realtime envelopes (`256..1,048,576`). When `KernRealtimeOptions` is also registered, the lower limit is enforced. |
| `RegisterHealthCheck` | `true` | Registers the redacted `kern_redis` `PING` health check. |
| `ConnectionMultiplexer` | `null` | Optional caller-owned `IConnectionMultiplexer` (not disposed by DI). |
| `ConnectionMultiplexerFactory` | `null` | Optional factory returning a DI-owned `IConnectionMultiplexer` (disposed on shutdown). Do not set together with `ConnectionMultiplexer`. |

## Multi-Node, Cluster & Security Guarantees

- **Authoritative Redis clock:** All production expirations, sliding refreshes, fixed-window buckets, idempotency leases, and lock leases call Redis `TIME` inside atomic Lua scripts so skewed web-node clocks never drift.
- **Redis Cluster slot safety:** Multi-key Lua scripts use Redis hash tags (`{prefix:cache}`, `{prefix:rl}`, `{prefix:auth}`, `{prefix:lock}`, `{prefix:idem}`) so related hashes, lookup keys, fencing counters, and sorted-set indexes share a single hash slot.
- **Native TTL + explicit pruning:** In production mode, cache entries, rate-limit buckets, auth sessions, idempotency entries, and lock leases carry native `PEXPIREAT` TTLs so Redis reclaims expired memory automatically, while `PruneExpiredAsync` also cleans index sets and revoked sessions. Lock fencing counter keys (`{prefix:lock}:fence:{sha256}`) intentionally have **no TTL** so fencing tokens strictly increase forever.
- **Secret & PII redaction (Rule 14):**
  - `KernRedisValidator` aggregates all startup errors via `KernStartupException` without ever echoing raw connection strings, hosts, passwords, or parser messages.
  - `KernRedisHealthCheck` reports `HealthCheckResult.Unhealthy("Redis connection failed (<ExceptionType>).")` with no exception message, host, or credentials attached.
  - `RedisRateLimitStore`, `RedisAuthSessionStore`, `RedisLockStore`, and `RedisIdempotencyStore` hash partition keys, user IDs, lock names, and idempotency scope keys with SHA-256 for Redis keyspace identifiers so raw identifiers do not appear in key listings.
  - Telemetry reuses `KernDiagnostics.CacheSource`/`CacheOperations`, `KernDiagnostics.RateLimitingSource`/`RateLimitDecisions`, `KernDiagnostics.LocksSource`/`LockOperations`, and `KernDiagnostics.IdempotencySource`/`IdempotencyRequests` with static driver/operation/outcome tags (and truncated SHA-256 `kern.lock.name_hash` / `kern.idempotency.key_hash` on spans).
- **No sync-over-async:** `RedisCacheStore` invokes `StackExchange.Redis`'s native synchronous `IDatabase.ScriptEvaluate` for synchronous `IDistributedCache` methods.

## Related Guides

- [Realtime & Broadcasting](./realtime.md)
- [Caching](./cache.md)
- [Rate Limiting](./rate-limiting.md)
- [Authentication & Sessions](./auth.md)
- [Distributed Locks](./locks.md)
- [HTTP Idempotency](./idempotency.md)
