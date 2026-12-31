# Containers, Roles, and Graceful Drain

Kern ships a single application binary (`KernApp.RunAsync`) that can run as a full monolith, a dedicated HTTP/SignalR web node, or a dedicated background worker node.

Every project generated with `kern new` (`--template ssr` or `--template inertia`) includes a multi-stage `Dockerfile` and `.dockerignore` ready for production container deployments.

## Container Base Images

| Stage | Base image | Purpose |
| --- | --- | --- |
| Frontend (Inertia only) | `node:22-alpine` | Builds Vite assets into `wwwroot/build` before `dotnet publish` so `MapStaticAssets()` embeds and hashes every bundle. |
| Build | `mcr.microsoft.com/dotnet/sdk:11.0` | Restores and publishes the .NET 11 application in `Release` mode. |
| Runtime | `mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra` | Minimal non-root (`USER $APP_UID`) Ubuntu chiseled runtime on port `8080` with ICU and `tzdata` included (required by Npgsql, IANA time zones, and `Cronos`). |

Chiseled runtime images do not include a shell, `curl`, or `wget`. Configure external HTTP probes on port `8080`:

- **Liveness:** `GET /up` — executes only checks tagged `KernHealthTags.Live` (`"live"`), staying cheap with zero external I/O by default.
- **Readiness:** `GET /ready` — executes all checks tagged `KernHealthTags.Ready` (`"ready"`) across Postgres (`postgres`, `postgres_migrations`), Redis (`kern_redis`), object storage (`kern_storage`), and mail transport reachability (`kern_mail`), returning redacted JSON `{ status, checks: [{ name, status, description, durationMs }] }` (`200` for Healthy/Degraded, `503` for Unhealthy, `Cache-Control: no-store, no-cache`).

Both `/up` and `/ready` are excluded from default observability tracing/metrics (`KernObservabilityOptions`) and global rate limiting (`KernRateLimitingOptions`).

## Runtime Roles

Select the process role with `--role <all|web|worker>` or the `KERN_ROLE` environment/configuration variable.

**Precedence:** CLI `--role` > `KERN_ROLE` configuration/environment variable > `KernOptions.Role` (defaults to `KernAppRole.All`).

| Role | HTTP & SignalR | Background Workers |
| --- | --- | --- |
| `all` (default) | Serves `/up`, `/ready`, web UI, API routes, static assets, and SignalR hubs. | Runs `KernSchedulerHostedService`, `KernTickHostedService`, and `KernOutboxRelayService` when configured. Set `KernJobsOptions.EnableEmbeddedWorker = true` (or run `queue:work`) to execute queued jobs in-process. |
| `web` | Serves `/up`, `/ready`, web UI, API routes, static assets, and SignalR hubs. | Skips queue worker, scheduler, tick, and outbox relay hosted services. Producer APIs (`IKernQueue`, `IKernOutbox`, `IKernBroadcaster`) remain registered so requests can enqueue work. |
| `worker` | Exposes only `/up` (liveness) and `/ready` (readiness); skips web UI, API routes, middleware, static assets, and SignalR hub mapping. | Automatically runs `KernQueueWorkerHostedService`, `KernSchedulerHostedService`, `KernTickHostedService`, and `KernOutboxRelayService`. `IKernBroadcaster` and `IRealtimeBackplane` remain available so jobs can push broadcasts to web nodes. |

Unknown, blank, whitespace-only, missing, or duplicate role values fail startup loudly with `KernStartupException` alongside all other startup validation errors.

## Connectivity Checks with `doctor`

Run the built-in `doctor` command before traffic cutover or when diagnosing a deployment:

```bash
# Pretty table output (exit 0 for Healthy/Degraded, exit 1 for Unhealthy)
dotnet run -- doctor
# Or via the global CLI tool
kern doctor

# Machine-readable JSON output
kern doctor --json
```

`doctor` executes all `ready`-tagged `HealthCheckService` checks plus configuration sanity checks (extensible via DI-registered `IKernDoctorCheck`), including:

- Active runtime role and environment (`config:runtime_role`).
- Liveness and readiness endpoint configuration (`config:health_endpoints`).
- Graceful shutdown timeout sanity (`config:shutdown_timeout`).
- Warnings (`Degraded`) when in-memory core stores, storage driver, or mail transport are active in `Production`.

All readiness and `doctor` descriptions are passed through `KernDoctorRedactor` so connection string passwords, bearer/basic tokens, URI credentials, API keys, sensitive headers, long hex secrets, and email addresses are never emitted (Rule 14). Unknown, duplicate, blank, positional, or oversized arguments are rejected with exit code `1`.

## Two-Node `web` + `worker` Deployment Example

Build once from the same image and run separate `web` and `worker` containers pointing at the same PostgreSQL database:

```bash
# Build the image (for a scaffolded app run from the app root; for Kern.Playground use -f samples/Kern.Playground/Dockerfile .)
docker build -t my-kern-app:latest .

# Run one-off migrations before rolling out new nodes
docker run --rm \
  -e DATABASE_URL="Host=postgres;Port=5432;Database=app;Username=app;Password=secret" \
  my-kern-app:latest db:migrate

# Start a stateless web node
docker run -d --name kern-web \
  -p 8080:8080 \
  -e KERN_ROLE=web \
  -e DATABASE_URL="Host=postgres;Port=5432;Database=app;Username=app;Password=secret" \
  my-kern-app:latest

# Start a dedicated worker node (CLI flag overrides KERN_ROLE if both are set)
docker run -d --name kern-worker \
  -e DATABASE_URL="Host=postgres;Port=5432;Database=app;Username=app;Password=secret" \
  my-kern-app:latest --role worker
```

Both nodes expose `GET http://<container>:8080/up` for orchestrator health probes. Web nodes scale horizontally without sticky sessions (sessions, Data Protection keys, caches, rate limits, and realtime fanout run over PostgreSQL or optional Redis via `Kern.Redis`).

## Graceful SIGTERM Drain

When a container receives `SIGTERM`:

1. **Web nodes** stop accepting new requests and drain active HTTP requests and SignalR connections within `HostOptions.ShutdownTimeout` (configurable via `KernOptions.ShutdownTimeout`, default `30s`).
2. **Worker nodes** (`KernQueueWorker`):
   - Immediately stop claiming new jobs from PostgreSQL.
   - Release any unread buffered jobs back to the queue with `preserveAttempt: true`.
   - Wait up to `KernJobsOptions.ShutdownDrainTimeout` (default `25s`, automatically capped inside `HostOptions.ShutdownTimeout` to leave headroom for lease release) for in-flight jobs to finish and acknowledge.
   - Cancel any still-running jobs after the drain window expires, stop their lease heartbeats, dispose overlap lock leases, and explicitly release their queue leases with `preserveAttempt: true` using a bounded `5s` settlement timeout independent of the host shutdown token.
   - Another worker node claims and executes the released jobs immediately without waiting for the lease expiry window.

### Tuning Drain Timeouts

Set `KernOptions.ShutdownTimeout` in `Bootstrap/AppOptions.cs` (must be non-negative) and `KernJobsOptions.ShutdownDrainTimeout` (must be non-negative, smaller than your orchestrator's termination grace period):

```csharp
KernOptions options = new()
{
    ShutdownTimeout = TimeSpan.FromSeconds(30),
};

options.Packages.Add(new KernJobsPackage(jobs =>
{
    jobs.ShutdownDrainTimeout = TimeSpan.FromSeconds(25);
}));
```

In Kubernetes, set `terminationGracePeriodSeconds` slightly above `ShutdownTimeout` (for example, `35`–`45` seconds) so SIGKILL does not preempt lease release.

## Verifying Locally with `Kern.Playground`

Build the living reference monolith image from the repository root:

```bash
docker build -f samples/Kern.Playground/Dockerfile -t kern-playground:local .
```

Run `web` and `worker` containers against a local PostgreSQL instance and probe `/up`:

```bash
docker run -d --rm --name pg-web --network host \
  -e DATABASE_URL="Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern" \
  kern-playground:local --role web

docker run -d --rm --name pg-worker --network host \
  -e ASPNETCORE_HTTP_PORTS=8081 \
  -e DATABASE_URL="Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern" \
  kern-playground:local --role worker
```

## See Also

- [Local Multi-Node Cluster with .NET Aspire](local-cluster.md)
- [Multi-Node Load Testing](load-testing.md)
