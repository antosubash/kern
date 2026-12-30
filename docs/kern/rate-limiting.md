# Multi-Node Rate Limiting

`Kern.RateLimiting` provides stateless, multi-node rate limiting built directly on ASP.NET Core's `RateLimiter` middleware and `System.Threading.RateLimiting` (`Microsoft.AspNetCore.App`) with **zero new NuGet packages**. Fixed-window counters sit behind `IRateLimitStore`: in production, `PostgresRateLimitStore` persists atomic window counters in PostgreSQL (`kern_rate_limits`) so every web node enforces one shared budget without Redis or sticky sessions. In tests and zero-config local development, `InMemoryRateLimitStore` provides an isolated in-memory fake driven by `TimeProvider`.

## Architecture

| Component | Role |
| --- | --- |
| `KernRateLimitingPackage` | `IKernPackage` registering `RateLimiter` middleware, `IRateLimitStore`, startup validation, and the `ratelimit:*` CLI commands. |
| `KernRateLimitingOptions` | Declares named fixed-window policies (`AddFixedWindow`), optional `GlobalPolicy`, excluded global paths (`ExcludeGlobalPath`), and `PostgresConnectionString`. |
| `KernRateLimitPartition` | Partition key helpers (`ByUserOrIp`, `ByIp`, `ByUser`) built from ASP.NET Core `HttpContext.User` and `HttpContext.Connection.RemoteIpAddress`. |
| `DistributedFixedWindowRateLimiter` | `System.Threading.RateLimiting.RateLimiter` subclass delegating permit acquisition to `IRateLimitStore` and emitting redacted diagnostics. |
| `IRateLimitStore` | Driver interface for `TryAcquireFixedWindowAsync`, `ResetPartitionAsync`, `PruneExpiredAsync`, `ListActiveAsync`, and `EnsureSchemaAsync`. |
| `PostgresRateLimitStore` | Multi-node PostgreSQL store using an atomic CTE upsert on `kern_rate_limits`, lock-free DDL fast-path, and authoritative database `now()` clock. |
| `RedisRateLimitStore` (`Kern.Redis`) | Optional Redis store using atomic fixed-window Lua scripts on Redis `TIME` with SHA-256 hashed keyspace identifiers; see [Redis Backplane Drivers](./redis.md). |
| `InMemoryRateLimitStore` | Thread-safe, `TimeProvider`-driven in-memory fake implementing the same `IRateLimitStore` contract for unit tests and local dev. |
| `KernRateLimitingValidator` | Aggregates all invalid policy, path, and connection string settings before the first request without echoing raw credentials (Rules 10 & 14). |
| CLI Commands | `ratelimit:list`, `ratelimit:reset`, and `ratelimit:prune` registered through `KernRateLimitingPackage`. |

**Reuse ASP.NET Core built-ins (Rules 5 & 8):** Endpoints opt into named policies with standard `.RequireRateLimiting("policyName")` metadata. `Kern.RateLimiting` does not replace ASP.NET Core's `RateLimiter` middleware with custom HTTP middleware.

## Wiring in `Bootstrap/AppOptions.cs`

Register `KernRateLimitingPackage` in `options.Packages` — **after `KernAuthPackage`** so partitioners using `ByUserOrIp` or `ByUser` observe the authenticated `HttpContext.User`:

```csharp
using Kern.Auth;
using Kern.Core;
using Kern.RateLimiting;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    AppName = "MyApp",
    Packages =
    {
        new KernAuthPackage(auth =>
        {
            auth.PostgresConnectionString = databaseUrl;
        }),
        // Register after KernAuthPackage so ByUserOrIp/ByUser see HttpContext.User.
        new KernRateLimitingPackage(limits =>
        {
            limits.PostgresConnectionString = databaseUrl;
            limits.AddFixedWindow(
                "global",
                permitLimit: 120,
                window: TimeSpan.FromMinutes(1),
                partitionResolver: KernRateLimitPartition.ByUserOrIp);
            limits.AddFixedWindow(
                "auth",
                permitLimit: 10,
                window: TimeSpan.FromMinutes(1),
                partitionResolver: KernRateLimitPartition.ByIp);
            limits.GlobalPolicy = "global";
            limits.ExcludeGlobalPath("/up");
        }),
    },
};
```

When `PostgresConnectionString` is set, `PostgresRateLimitStore` (`DriverName == "postgres"`) is registered. When `null`, `InMemoryRateLimitStore` (`DriverName == "memory"`) is used for tests and zero-config local development.

Apply named policies to routes using standard Minimal API metadata:

```csharp
options.Routes.Api = static api =>
{
    api.MapPost("/login", LoginHandler.Handle).RequireRateLimiting("auth");
    api.MapGet("/ping", static () => Results.Ok(new { ok = true }));
};
```

> **Proxy headers:** `KernRateLimitPartition.ByIp` and `ByUserOrIp` read `HttpContext.Connection.RemoteIpAddress` and never trust raw `X-Forwarded-For` headers directly. Behind a reverse proxy, configure ASP.NET Core's Forwarded Headers middleware with explicit `KnownProxies` / `KnownIPNetworks`.

## Configuration (`KernRateLimitingOptions`)

| Member | Default | Description |
| --- | --- | --- |
| `PostgresConnectionString` | `null` | When set, stores distributed fixed-window counters in PostgreSQL (`kern_rate_limits`); when `null`, uses `InMemoryRateLimitStore`. Validated without echoing passwords. |
| `AddFixedWindow(name, permitLimit, window, partitionResolver?)` | — | Registers a named fixed-window policy (defaults to `KernRateLimitPartition.ByUserOrIp`). Rejects blank, invalid (`^[a-z][a-z0-9:._-]*$`, max 64 chars), or duplicate policy names, non-positive `permitLimit`, and `window` outside 1 second to 7 days. |
| `GlobalPolicy` | `null` | Optional name of a registered policy enforced across all endpoints except excluded paths. Must reference an existing policy. |
| `ExcludeGlobalPath(path)` | `["/up"]` | Excludes a path prefix (e.g., `/up` or `/assets`) from `GlobalPolicy`. Rejects blank paths, paths not starting with `/`, and query strings/fragments. |
| `ClearExcludedPaths()` | — | Clears the excluded path list (including the default `/up` exclusion). |

All invalid settings are aggregated by `KernRateLimitingValidator` into a single `KernStartupException` before Kestrel binds. Invalid `PostgresConnectionString` messages never include the raw connection string or password.

## Partition Helpers (`KernRateLimitPartition`)

| Helper | Partition Key | Notes |
| --- | --- | --- |
| `ByUserOrIp(HttpContext)` | Authenticated `ClaimTypes.NameIdentifier` (`user:{id}`), falling back to client IP (`ip:{address}` or `ip:unknown`) | Requires `KernRateLimitingPackage` to be registered after `KernAuthPackage`. |
| `ByIp(HttpContext)` | `HttpContext.Connection.RemoteIpAddress` (`ip:{address}` or `ip:unknown`) | Does not read raw `X-Forwarded-For` headers. |
| `ByUser(HttpContext)` | Delegates to `ByUserOrIp(HttpContext)` | Uses authenticated `NameIdentifier` when present, falling back to client IP. |

## PostgreSQL Schema (`kern_rate_limits`)

`PostgresRateLimitStore` provisions `kern_rate_limits` automatically on first use without startup races across booting nodes:

- **Table & tuning:** Stores `partition_key` (`text`), `window_start` (`timestamptz`), `window_end` (`timestamptz`), and `hit_count` (`integer`) with primary key `(partition_key, window_start)`, `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, `autovacuum_analyze_scale_factor = 0.01`, and index `ix_kern_rate_limits_window_end` on `(window_end)`. Partition keys are formatted as `{policyName}:{rawKey}` by `KernDistributedRateLimiterPolicy`.
- **Atomic CTE upsert:** Each `TryAcquireFixedWindowAsync` call executes a single atomic CTE upsert against `kern_rate_limits`. It computes the aligned fixed window, inserts or increments `hit_count` only when `hit_count <= @permitLimit - @permitCount`, and rejects oversized `permitCount > permitLimit` immediately without consuming quota.
- **Lock-free DDL fast-path:** Checks `to_regclass('kern_rate_limits') IS NOT NULL AND to_regclass('ix_kern_rate_limits_window_end') IS NOT NULL` *before* opening a transaction so normal traffic avoids DDL `ShareLock` contention.
- **Advisory-locked creation:** When schema objects are missing, acquires `SELECT pg_advisory_xact_lock(739182650);` inside a transaction (distinct from queue `739182645`, workflow `739182646`, AI session `739182647`, auth `739182648`, and cache `739182649`), re-checks `to_regclass(...)`, and creates missing objects.
- **Authoritative database clock:** In production (`useClientClock: false`), window rollover, `Retry-After` calculations, active bucket listing, and expired-row pruning use PostgreSQL `now()` so host clock skew across nodes cannot drift limits. Tests pass `useClientClock: true` with `FakeTimeProvider`.

## Privacy & Redaction (Rule 14)

- **Telemetry (`KernDiagnostics.RateLimitingName` / `"Kern.RateLimiting"`):**
  - **Source:** `KernDiagnostics.RateLimitingSource` (`kern.ratelimit.acquire`)
  - **Counter:** `KernDiagnostics.RateLimitDecisions` (`kern.ratelimit.decisions`, unit `{decision}`)
  - **Tags:** `kern.ratelimit.policy` and `kern.ratelimit.outcome` (`acquired` / `rejected`) only.
  - Partition keys, user IDs, emails, and client IP addresses are **never** emitted in activity names, activity tags, metric tags, or validation/exception messages.
- **HTTP `429 Too Many Requests` responses:**
  - Sets the standard `Retry-After` header (integer seconds, minimum `1`).
  - Returns redacted JSON `{ "error": "Too many requests.", "retryAfterSeconds": <n> }`, omitting the partition key, policy name, and client IP.

## CLI Commands

Registered automatically by `KernRateLimitingPackage`:

| Command | Behavior |
| --- | --- |
| `ratelimit:list [--limit <1-1000>]` | Lists active (non-expired) rate-limit buckets ordered by hit count descending and window end descending (default limit `50`, max `1000`). |
| `ratelimit:reset <partitionKey>` | Deletes all buckets for the specified partition key (without echoing the key in confirmation or error output). Returns exit code `1` if no buckets matched. |
| `ratelimit:prune` | Deletes expired rows from the backing store and reports how many buckets were removed. |

```bash
dotnet run --project samples/Kern.Playground -- ratelimit:list --limit 25
dotnet run --project samples/Kern.Playground -- ratelimit:reset auth:ip:127.0.0.1
dotnet run --project samples/Kern.Playground -- ratelimit:prune
```

## Testing

- **Shared contract tests:** Run one `[Theory]` test suite against both `InMemoryRateLimitStore` and `PostgresRateLimitStore` (`useClientClock: true` + `FakeTimeProvider`) using an isolated `KernPostgresTestDatabase` per test (Rules 19 & 21).
- **Concurrency burst test:** Fire parallel `TryAcquireFixedWindowAsync` calls against PostgreSQL for a fixed limit and assert the exact acquired/rejected split.
- **Multi-node HTTP tests:** Spin up two separate `KernApp` instances sharing one `KernPostgresTestDatabase` and verify they consume one combined budget and return `429` with `Retry-After` and redacted JSON.
- **Telemetry redaction tests:** Attach `ActivityListener` and `MeterListener` on `KernDiagnostics.RateLimitingName`, acquire permits using sensitive partition keys (e.g., `"user:secret-email@example.com"`), and verify no tag contains the key or prefix.
