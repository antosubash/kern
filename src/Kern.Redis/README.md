# Kern.Redis

Optional Redis backplane drivers for [Kern](https://github.com/antosubash/kern) multi-node subsystems that outgrow PostgreSQL `LISTEN`/`NOTIFY` or PostgreSQL-backed cache, rate-limiting, auth session, and distributed lock stores.

## Included Drivers

- `RedisRealtimeBackplane` (`IRealtimeBackplane`) — Redis Pub/Sub fanout with auto-reconnect (via `StackExchange.Redis`), envelope validation, and UTF-8 payload byte-size guards.
- `RedisCacheStore` (`IKernCacheStore` / `IDistributedCache`) — Hash + expiry ZSET + atomic Lua scripts backing `HybridCache` L2 using Redis server `TIME`, with native synchronous `IDatabase` methods.
- `RedisRateLimitStore` (`IRateLimitStore`) — Atomic fixed-window Lua scripts using Redis server `TIME` with SHA-256 hashed Redis key names so raw partition keys and IPs never appear in keyspace listings.
- `RedisAuthSessionStore` (`IAuthSessionStore`) — TTL-bound hashed session records with key-hash lookup and per-user revocation index ZSETs.
- `RedisLockStore` (`ILockStore`) — Atomic Lua scripts using Redis server `TIME`, persistent `INCR` fencing counters with no TTL, Cluster-safe `{prefix:lock}` hash tag, and SHA-256 hashed keys/values.

## Quick Start

```csharp
options.Packages.Add(new KernRedisPackage(redis =>
{
    redis.ConnectionString = builder.Configuration["Redis:ConnectionString"];
    redis.KeyPrefix = "myapp";
}));
```

`KernRedisPackage` validates all options at startup without echoing raw connection strings or passwords, registers a redacted `PING` health check (`kern_redis`), and replaces enabled subsystem drivers regardless of package registration order.
