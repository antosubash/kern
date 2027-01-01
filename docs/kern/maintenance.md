# Cluster-Wide Maintenance Mode (`app:down` / `app:up`)

Kern provides multi-node maintenance mode backed by PostgreSQL (`kern_maintenance_state`), Redis (`RedisMaintenanceStore`), or `InMemoryMaintenanceStore` for local development and tests — never node-local files.

## Wiring

Register `KernMaintenancePackage` in `Bootstrap/AppOptions.cs` (after `KernAuthPackage` when using `BypassAuthorizationPolicy` so `HttpContext.User` is already populated):

```csharp
options.Packages.Add(new KernMaintenancePackage(maintenance =>
{
    if (usePostgres)
    {
        maintenance.PostgresConnectionString = databaseConnectionString;
    }

    maintenance.BypassAuthorizationPolicy = "KernAdmin";
}));
```

When `KernRedisPackage` is registered with `UseMaintenance = true` (the default), `IMaintenanceStore` is automatically switched to `RedisMaintenanceStore` using a Cluster-safe `{prefix:maint}:state` hash tag and Redis server `TIME`.

## CLI Commands

Enable maintenance mode across all nodes:

```bash
# Default: returns 503 with Retry-After: 60; queue workers keep running
kern app:down

# Custom retry window, message, and pause new queue claims
kern app:down --retry 120 --message "Database upgrade in progress." --pause-workers

# Configure a bypass secret safely via stdin (plaintext is hashed with SHA-256; never pass --secret on argv)
printf '%s' "$MAINTENANCE_BYPASS_SECRET" | kern app:down --retry 60 --secret-stdin
```

Bring the cluster back online:

```bash
kern app:up
```

## Request Handling & Bypasses

- **Inactive fast path:** Each node caches maintenance state in an instance-scoped volatile snapshot for `CacheTtl` (default `5s`), so inactive requests perform zero allocations and zero database/Redis round-trips.
- **Health probes always pass:** `HealthPath` (`/up`), `ReadinessPath` (`/ready`), `/vendor/kern-ui/kern-ui.css`, and any configured `ExcludedPaths` remain reachable during maintenance.
- **Authorization policy bypass:** Authenticated users who satisfy `BypassAuthorizationPolicy` (such as `"KernAdmin"`) bypass maintenance mode and can access the app and `/_kern/admin`.
- **Bypass secret & cookie:** Sending a matching secret in `X-Kern-Maintenance-Bypass` (verified in constant time against the stored SHA-256 hash) mints a Data Protection–encrypted `HttpOnly` cookie (`__Kern.MaintenanceBypass`) so subsequent browser navigations also pass. Re-enabling with a new secret or running `app:up` invalidates previous bypass cookies.
- **503 responses:** Browser requests receive a zero-JS Rule 16 HTML page (`503 Service Unavailable`, `Retry-After`, `Cache-Control: no-store`). `/api/*`, `X-Inertia: true`, and `Accept: application/json` requests receive RFC 7807 `application/problem+json`.

## Queue Workers & Admin Dashboard

- **Queue workers:** By default, `KernQueueWorker` continues processing jobs during `app:down` so maintenance backfills and notifications can drain. Passing `--pause-workers` pauses new job claims across all worker nodes while allowing in-flight jobs to finish cleanly.
- **Admin dashboard:** `Kern.Contrib.Admin` (in [`antosubash/kern-contrib`](https://github.com/antosubash/kern-contrib)) displays a redacted active maintenance banner (driver, `Retry-After`, and worker pause status) without ever exposing bypass secrets or hashes.
