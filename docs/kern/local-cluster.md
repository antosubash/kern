# Local Multi-Node Cluster with .NET Aspire

`samples/Kern.AppHost` is an **optional** .NET Aspire AppHost that runs a realistic multi-node `Kern.Playground` cluster locally with one command:

- **PostgreSQL** (`postgres` container + `kern` database)
- **Redis** (`redis` container backing Realtime, Cache, Rate Limiting, Auth sessions, Distributed Locks, and HTTP Idempotency via `Kern.Redis`)
- **MinIO** (`cgr.dev/chainguard/minio` container exposing S3 API and web console, plus `minio-init` using `cgr.dev/chainguard/minio-client` to create the configured bucket)
- **One-shot migrations** (`migrations` running `Kern.Playground db:migrate` before nodes boot)
- **Two web nodes** (`web-a` and `web-b` running `--role web` with `/up` health checks)
- **One worker node** (`worker` running `--role worker` with `/up` health check)
- **Built-in OTLP dashboard** (Aspire injects `OTEL_EXPORTER_OTLP_ENDPOINT` automatically into every node so `KernObservabilityPackage` streams traces, metrics, and logs straight into the dashboard)

> **Aspire is strictly optional.** Zero `src/Kern.*` packages reference any `Aspire.*` package or SDK. You can keep developing against a single PostgreSQL database or Docker containers without Aspire.

## Prerequisites

- .NET SDK 11
- Docker (or a Docker-compatible container runtime) running locally

## Starting the Cluster

From the repository root:

```bash
dotnet run --project samples/Kern.AppHost
```

Aspire prints the dashboard URL in the console output. From the dashboard you can:

1. Inspect health and startup order (`postgres` -> `migrations` -> `web-a`, `web-b`, `worker`; `minio` -> `minio-init`).
2. Copy the local URLs for `web-a`, `web-b`, and the MinIO console.
3. Inspect distributed traces, metrics, and structured logs across all three nodes.

Per-run ephemeral credentials and signing secrets (`MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD`, `STORAGE_SIGNING_SECRET`, `WEBHOOK_SIGNING_SECRET`) are generated automatically with `RandomNumberGenerator.GetBytes(32)` so the cluster starts non-interactively with zero hardcoded secrets. Each `DotnetProjectResource` excludes `Kern.Playground`'s `launchSettings.json` port (`5178`) so `migrations`, `web-a`, `web-b`, and `worker` bind distinct dynamic ports, and sets `MSBUILDUSESERVER=0` on coordinated builds to avoid the MSBuild 18.12 `-mt` + `RoslynCodeTaskFactory` bug (`dotnet/msbuild#15636`).

## Optional Configuration Overrides

`KernAppHostOptions` strictly validates every `KERN_APPHOST_*` environment variable and fails loudly on blank, malformed, out-of-range, colliding, or unknown settings:

| Environment variable | Default | Constraints |
| --- | --- | --- |
| `KERN_APPHOST_BUCKET` | `kern-playground` | Valid lowercase S3 bucket name (`3`–`63` chars, no `..`, not an IP address) |
| `KERN_APPHOST_WEB_NODES` | `2` | Integer from `1` to `10` (named `web-a`, `web-b`, ...) |
| `KERN_APPHOST_MINIO_API_PORT` | `9000` | Integer from `1024` to `65535`; must differ from console port |
| `KERN_APPHOST_MINIO_CONSOLE_PORT` | `9001` | Integer from `1024` to `65535`; must differ from API port |

Example with custom ports and three web nodes:

```bash
KERN_APPHOST_WEB_NODES=3 \
KERN_APPHOST_MINIO_API_PORT=19000 \
KERN_APPHOST_MINIO_CONSOLE_PORT=19001 \
dotnet run --project samples/Kern.AppHost
```

## Verifying Multi-Node Behavior

### 1. Cross-node Redis backplane

`samples/Kern.Playground/Bootstrap/AppOptions.cs` checks the optional `REDIS_URL` environment variable. When set, it registers `KernRedisPackage` so both web nodes and the worker share Redis for:

- SignalR broadcast fan-out (`IRealtimeBackplane`)
- L2 `HybridCache` (`IKernCacheStore` / `IDistributedCache`)
- Rate limiting (`IRateLimitStore`)
- Auth session storage (`IAuthSessionStore`)
- Distributed locks (`ILockStore`)
- HTTP idempotency keys (`IIdempotencyStore`)

When `REDIS_URL` is omitted, `Kern.Playground` continues to use PostgreSQL (or in-memory fakes when `DATABASE_URL` is unset) unchanged.

### 2. Realtime fan-out across `web-a` and `web-b`

1. Connect a SignalR client to `http://<web-b>/_kern/realtime` and subscribe to the `tasks` channel.
2. Create or update a task via `POST http://<web-a>/api/tasks` (or `PATCH http://<web-a>/api/tasks/{id}`).
3. Confirm the `tasks` invalidation event arrives on the client connected to `web-b`.

### 3. Auth session revocation across `web-a` and `web-b`

1. Sign in via `POST http://<web-a>/api/auth/login` and keep the returned cookie.
2. Call `GET http://<web-b>/api/auth/me` with that cookie (`200 OK` — Data Protection keys and sessions are shared).
3. Connect a SignalR client to `http://<web-b>/_kern/realtime` using the cookie and subscribe to `users:{userId}`.
4. Sign out via `POST http://<web-a>/api/auth/logout` (or revoke via `DELETE http://<web-a>/api/auth/sessions/{id}`).
5. Confirm `GET http://<web-b>/api/auth/me` immediately returns `401 Unauthorized` and the SignalR connection on `web-b` is aborted.

### 4. Background worker processing

1. Dispatch a task via `POST http://<web-a>/api/tasks`.
2. In the Aspire dashboard, inspect the `worker` node logs and traces for `AuditTaskCreatedHandler` completing the queued `kern_jobs` entry.
3. Verify the job does not run on `web-a` or `web-b` (both run with `--role web`).

## See Also

- [Containers, Roles, and Graceful Drain](deployment.md)
- [Multi-Node Load Testing](load-testing.md)
- [Optional Redis Backplane](redis.md)
- [Observability and OpenTelemetry](observability.md)
