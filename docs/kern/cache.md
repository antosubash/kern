# Multi-Node Caching

`Kern.Cache` provides stateless, multi-node caching built directly on .NET 11's `Microsoft.Extensions.Caching.Hybrid` (`HybridCache`) backed by an `IDistributedCache` L2 store (`IKernCacheStore`). In production, entries persist in PostgreSQL (`PostgresCacheStore`) so all web and worker nodes share one L2 cache without Redis or sticky sessions. In tests and zero-config local development, `InMemoryCacheStore` provides an isolated in-memory L2 fake.

## Architecture

| Component | Role |
| --- | --- |
| `HybridCache` (`Microsoft.Extensions.Caching.Hybrid` `11.1.0`) | Provides fast node-local L1 memory caching, built-in stampede protection (single-flight factory execution), serialization, and logical expiration over L2. |
| `IKernCacheStore` (`: IDistributedCache`) | Extends ASP.NET Core's `IDistributedCache` with `DriverName` and prefix-scoped `CountActiveAsync`, `PruneExpiredAsync`, `ClearAsync`, and `EnsureSchemaAsync`. Registered as the same singleton instance for both `IKernCacheStore` and `IDistributedCache`. |
| `PostgresCacheStore` | Multi-node L2 PostgreSQL store persisting cache payloads in `kern_cache_entries` with lock-free DDL initialization and authoritative database clock expiration checks. |
| `RedisCacheStore` (`Kern.Redis`) | Optional Redis L2 store using hashes, expiry ZSETs, and atomic Lua scripts on Redis `TIME`; see [Redis Backplane Drivers](./redis.md). |
| `InMemoryCacheStore` | Thread-safe, `TimeProvider`-driven in-memory L2 fake implementing the exact same `IKernCacheStore` contract for unit tests and local development without PostgreSQL. |
| `KernCacheValidator` | Collects and reports all invalid cache configuration settings at once before Kestrel binds (Rule 10), without echoing raw connection strings or passwords (Rule 14). |
| CLI Commands | `cache:stats`, `cache:prune`, and `cache:clear --force` registered through `KernCachePackage`. |

**Reuse .NET built-ins (Rules 5 & 8):** `Kern.Cache` does not invent a custom cache serializer, stampede lock, or `IDistributedCache` rename-wrapper. Application code injects `HybridCache` directly for typed caching (`GetOrCreateAsync`, `SetAsync`, `RemoveAsync`) and `IDistributedCache` / `IKernCacheStore` only when raw bytes or store maintenance are needed.

### Typed Caching & Invalidation

Pass dependencies as state to keep the factory lambda `static` and avoid capturing scoped locals, or resolve a scoped `DbContext` through `IServiceScopeFactory` inside the factory so it never captures a request-scoped `DbContext`:

```csharp
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

public static class TaskStatsCache
{
    public const string Key = "tasks:stats";

    public static ValueTask<TaskStats> GetAsync(
        HybridCache cache,
        IServiceScopeFactory scopeFactory,
        CancellationToken cancellationToken) =>
        cache.GetOrCreateAsync(
            Key,
            scopeFactory,
            static async (factory, ct) =>
            {
                await using AsyncServiceScope scope = factory.CreateAsyncScope();
                AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                return await ComputeStatsAsync(db, ct);
            },
            cancellationToken: cancellationToken);

    public static ValueTask InvalidateAsync(
        HybridCache cache,
        CancellationToken cancellationToken) =>
        cache.RemoveAsync(Key, cancellationToken);
}
```

When a repository is already scoped for the current call and safe for the duration of the single-flight factory, you can pass it directly as the state argument (see `samples/Kern.Playground/Services/TaskStatsCache.cs`).

## Wiring in `Bootstrap/AppOptions.cs`

Register `KernCachePackage` via `options.Packages` (or call `services.AddKernCache(...)` explicitly and add the command classes to `options.Commands`):

```csharp
using Kern.Cache;
using Kern.Core;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    AppName = "MyApp",
    Packages =
    {
        new KernCachePackage(cache =>
        {
            cache.PostgresConnectionString = databaseUrl;
            cache.KeyPrefix = "myapp";
            cache.DefaultExpiration = TimeSpan.FromMinutes(5);
            cache.DefaultLocalCacheExpiration = TimeSpan.FromSeconds(5);
            cache.MaximumPayloadBytes = 1024 * 1024;
            cache.MaximumKeyLength = 512;

            // Escape hatch for HybridCacheOptions customization:
            cache.ConfigureHybridCache = hybrid =>
            {
                // Adjust HybridCacheOptions directly.
            };
        }),
    },
};
```

When `PostgresConnectionString` is set, `AddKernCache` registers `PostgresCacheStore` (`DriverName == "postgres"`). When it is `null`, it registers `InMemoryCacheStore` (`DriverName == "memory"`) for tests and zero-config local development.

## Configuration (`KernCacheOptions`)

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `PostgresConnectionString` | `string?` | `null` | When set, persists L2 cache entries in PostgreSQL (`kern_cache_entries`); when `null`, uses `InMemoryCacheStore`. Validated without echoing credentials. |
| `DefaultExpiration` | `TimeSpan` | `5m` (`TimeSpan.FromMinutes(5)`) | Default distributed L2 expiration applied to `HybridCache` entries and entries stored without an explicit expiration. Must be positive. |
| `DefaultLocalCacheExpiration` | `TimeSpan` | `5s` (`TimeSpan.FromSeconds(5)`) | Default node-local L1 expiration for `HybridCache`. Must be positive and less than or equal to `DefaultExpiration`. |
| `MaximumPayloadBytes` | `long` | `1048576` (1 MiB) | Maximum serialized entry payload size in bytes (`1024` to `67108864` / 64 MiB), enforced by both `HybridCache` and `IKernCacheStore`. |
| `MaximumKeyLength` | `int` | `512` | Maximum cache key length in characters (`16` to `1024`), enforced by `HybridCache` and `IKernCacheStore`. |
| `KeyPrefix` | `string?` | `null` | Optional prefix (max 64 chars, matching `^[a-z][a-z0-9:._-]*$`). Keys are stored as `{KeyPrefix}:{key}` so counts, prunes, and clears are scoped inside a shared database. |
| `ConfigureHybridCache` | `Action<HybridCacheOptions>?` | `null` | Escape hatch for configuring `HybridCacheOptions` directly after Kern applies its defaults. |

All invalid settings are aggregated by `KernCacheValidator` into a single `KernStartupException` before the first request. Invalid `PostgresConnectionString` values report a safe message that never contains the raw connection string or password.

## PostgreSQL Schema (`kern_cache_entries`)

`PostgresCacheStore` provisions `kern_cache_entries` automatically on first use with zero startup races across booting nodes:

- **Table & tuning:** Stores `key`, `value` (`bytea`), `expires_at`, `sliding_expiration_ms`, `absolute_expiration`, and `updated_at` with `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, `autovacuum_analyze_scale_factor = 0.01`, and a partial index `ix_kern_cache_entries_expires` (`WHERE expires_at IS NOT NULL`).
- **Lock-free DDL fast-path:** Checks `to_regclass(...) IS NOT NULL` for both table and index *before* opening a transaction so hot paths avoid DDL `ShareLock` contention under concurrent reads and writes.
- **Advisory-locked creation:** Only when the table or expiration index is missing does the store open a transaction, acquire `SELECT pg_advisory_xact_lock(739182649);` (distinct from queue `739182645`, workflow `739182646`, AI session `739182647`, and auth `739182648`), re-check `to_regclass(...)`, and create the missing objects.
- **Authoritative database clock:** In production (`useClientClock: false`), reads, writes, sliding refreshes, counts, and expired-row pruning evaluate time using PostgreSQL `now()` so clock skew across web nodes cannot keep stale entries alive or expire active entries prematurely. Tests can pass `useClientClock: true` with `FakeTimeProvider` for deterministic time control.
- **Sliding expiration clamping:** When both sliding and absolute expirations are provided, `Refresh` and `Get` extend the sliding expiration using `LEAST(...)` without ever exceeding the entry's `absolute_expiration` cap.
- **Prefix scoping:** Every stored key is stored as `{KeyPrefix}:{key}` when `KeyPrefix` is set. `CountActiveAsync`, `PruneExpiredAsync`, and `ClearAsync` escape SQL `LIKE` metacharacters (`\`, `%`, `_`) and filter strictly to the configured prefix, so clearing or pruning `"alpha"` never affects `"beta"` in a shared database.

## Privacy & Telemetry Redaction (Rule 14)

`Kern.Cache` emits traces and metrics through `KernDiagnostics.CacheSource` and `KernDiagnostics.CacheMeter` (`KernDiagnostics.CacheName`, `"Kern.Cache"`):

- **Counter:** `kern.cache.operations` (`{operation}`)
- **Activities:** `kern.cache.get`, `kern.cache.set`, `kern.cache.refresh`, `kern.cache.remove`, `kern.cache.prune`, `kern.cache.clear`, `kern.cache.count`
- **Tags:** `kern.cache.operation` and `kern.cache.outcome` (`hit`, `miss`, `ok`) only.
- **Strict redaction:** Cache keys and cached values are **never** emitted in `Activity` tags, metric tags, or validation/exception messages. Keys frequently contain tenant IDs, email addresses, or resource identifiers, and values can contain sensitive domain or session data.

## CLI Commands

Register commands via `KernCachePackage` (or register `CacheStatsCommand`, `CachePruneCommand`, and `CacheClearCommand` in `options.Commands`):

| Command | Behavior |
| --- | --- |
| `cache:stats` | Reports the active driver name, prefix, and active entry count via `CountActiveAsync` without printing keys or values. |
| `cache:prune` | Deletes expired entries within the configured `KeyPrefix` and reports how many rows were removed. |
| `cache:clear --force` | Deletes all entries within the configured `KeyPrefix`. Refuses to run (exit code `1`) unless `--force` is supplied, leaving cached entries intact. |

```bash
dotnet run --project samples/Kern.Playground -- cache:stats
dotnet run --project samples/Kern.Playground -- cache:prune
dotnet run --project samples/Kern.Playground -- cache:clear --force
```

## Multi-Node Behavior

- Every web and worker node holds a fast local L1 memory cache (bounded by `DefaultLocalCacheExpiration`) backed by the shared PostgreSQL L2 table (`kern_cache_entries`).
- When Node A populates a key via `HybridCache.GetOrCreateAsync`, Node B reads the serialized value directly from PostgreSQL L2 without re-running its factory.
- When Node B calls `HybridCache.RemoveAsync`, the L2 row is deleted immediately; once Node A's L1 entry expires (within `DefaultLocalCacheExpiration`), Node A misses L1 and L2 and recomputes a fresh value.

## Testing

- **Shared contract tests:** Run one shared `[Theory]` suite against both `InMemoryCacheStore` and `PostgresCacheStore` (`useClientClock: true` + `FakeTimeProvider`) backed by an isolated `KernPostgresTestDatabase` per test (Rule 19 & Rule 21).
- **Multi-node L1/L2 tests:** Build two separate `ServiceProvider` instances pointing at the same `KernPostgresTestDatabase` with a short `DefaultLocalCacheExpiration` to verify cross-node hits and invalidation.
- **Telemetry redaction tests:** Attach `ActivityListener` and `MeterListener` filtered to `KernDiagnostics.CacheName`, read/write sentinel keys and values, and assert that no activity or measurement tag contains either secret.
