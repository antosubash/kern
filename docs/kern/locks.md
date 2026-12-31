# Distributed Locks (`IKernLock`)

Kern provides multi-node distributed locks with strictly monotonically increasing **fencing tokens** so multiple web and worker nodes can coordinate exclusive critical sections without node-local primitives like `SemaphoreSlim` (Rule 9).

- **Core API, fake & CLI (`Kern.Core.Locks`):** `IKernLock`, `IKernLockLease`, `ILockStore`, `KernLockManager`, `InMemoryLockStore`, `KernLockValidation`, `KernLockContentionException`, and `lock:list` / `lock:release` commands.
- **PostgreSQL driver & package (`Kern.Data.Locks`):** `KernLocksPackage`, `KernLocksOptions`, `KernLocksValidator`, `AddKernLocks`, and `PostgresLockStore` (`kern_locks` table, advisory lock `739182653`, authoritative `now()` clock).
- **Redis driver (`Kern.Redis`):** `RedisLockStore` (atomic Lua scripts using Redis server `TIME`, persistent counter key with no TTL, Cluster-safe `{prefix:lock}` hash tag, and SHA-256 hashed keys/values).

## Package & Wiring in `Bootstrap/AppOptions.cs`

Register `KernLocksPackage` inside `Bootstrap/AppOptions.cs`:

```csharp
using Kern.Core;
using Kern.Data.Locks;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    AppName = "MyApp",
    Packages =
    {
        new KernLocksPackage(locks =>
        {
            if (!string.IsNullOrWhiteSpace(databaseUrl))
            {
                locks.PostgresConnectionString = databaseUrl;
            }
        }),
    },
};
```

When `PostgresConnectionString` is `null`, `KernLocksPackage` registers `InMemoryLockStore` for tests and zero-config local development. To use Redis instead, add `KernRedisPackage` (order relative to `KernLocksPackage` does not matter); see [Redis Backplane Drivers](./redis.md).

## Acquiring & Using Leases

Inject `IKernLock` and acquire a time-limited lease with `await using`:

```csharp
using Kern.Core.Locks;

await using IKernLockLease? lease = await locks.TryAcquireAsync(
    "billing:invoice-run",
    ttl: TimeSpan.FromMinutes(1),
    wait: TimeSpan.FromSeconds(5),
    cancellationToken: cancellationToken);

if (lease is null)
{
    return; // Another node holds the lock.
}

// Pass lease.FencingToken to downstream writes that must reject stale holders.
await RunBillingAsync(lease.FencingToken, cancellationToken);

// Optional: extend the lease during long-running work.
bool renewed = await lease.RenewAsync(TimeSpan.FromMinutes(2), cancellationToken);
```

- `TryAcquireAsync` returns `null` if the lock cannot be acquired before `wait` elapses.
- `AcquireAsync` throws `KernLockContentionException` (a subclass of `TimeoutException`) containing only the SHA-256 hash prefix of the lock name.
- `RenewAsync` and `ReleaseAsync` succeed only when `owner_token`, `fencing_token`, and active expiry all match.
- `ReleaseAsync` is idempotent, and `DisposeAsync` performs a best-effort release without masking body exceptions.

## Validation Bounds

`KernLockValidation` rejects invalid inputs before touching backing storage and never echoes raw lock names in exceptions (Rule 14):

| Parameter | Rule |
| --- | --- |
| `name` | Non-blank, max 200 characters, no control or null characters. |
| `ttl` | Greater than `TimeSpan.Zero`, max 24 hours. |
| `wait` | Non-negative, max 5 minutes. |
| `limit` | Integer between `1` and `1000`. |

## Multi-Node & Fencing Guarantees

- **Strict monotonicity across releases and expiries:**
  - `PostgresLockStore` retains the row in `kern_locks` on `ReleaseAsync` and `ForceReleaseAsync` by setting `expires_at = to_timestamp(0)`, so subsequent `ON CONFLICT ... DO UPDATE` acquisitions always increment `fencing_token`.
  - `RedisLockStore` stores fencing counters at `{prefix:lock}:fence:{sha256(name)}` with `INCR` and **no TTL**, so counters never reset even after lease hashes expire or are deleted.
  - `InMemoryLockStore` retains per-name entries with `DateTimeOffset.UnixEpoch` expiry so tests observe the exact same monotonic behavior.
- **Authoritative clocks:** Production stores evaluate expiry against PostgreSQL `now()` or Redis server `TIME`, never web/worker host clocks.
- **Lock-free DDL fast-path:** `PostgresLockSchema` checks `to_regclass('kern_locks')` and `to_regclass('ix_kern_locks_expires_at')` before taking transaction-scoped advisory lock `739182653`.
- **Non-reentrant:** Attempting to re-acquire an already held lock fails even with the same owner token.

## Telemetry & Privacy (Rule 14)

Operations emit traces on `KernDiagnostics.LocksSource` (`"Kern.Locks"`) and increment counter `kern.lock.operations` with tags:

- `kern.lock.operation` (`acquire`, `renew`, `release`)
- `kern.lock.outcome` (`acquired`, `contended`, `renewed`, `released`, `rejected`)
- `kern.lock.name_hash` (first 16 lowercase hex chars of `SHA-256(name)`)

Raw lock names are never emitted in traces, metrics, `LockSummary`, exception messages, or CLI output. `RedisLockStore` hashes lock names with SHA-256 before writing any Redis key, hash value, or sorted-set member.

## CLI Commands

```bash
# List active locks (displays SHA-256 name hashes, never raw names)
kern lock:list
kern lock:list --limit 25

# Force-release an active lock (requires explicit --force flag, Rule 11)
kern lock:release "playground:summarize-tasks" --force
```

`lock:release` refuses to run without `--force`, rejects unknown flags or extra arguments, preserves the monotonic fencing counter, and outputs only the SHA-256 hash prefix.

## Related Guides

- [Redis Backplane Drivers](./redis.md)
- [Queues & Scheduling](./queues.md)
- [Upgrading](./upgrading.md)
