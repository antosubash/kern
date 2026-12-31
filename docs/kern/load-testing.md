# Multi-Node Load Testing

`tools/Kern.LoadTest` is a non-packable .NET 11 load test harness that verifies Kern's multi-node behavior across HTTP page loads, API writes/reads, background worker queue throughput, and cross-node SignalR realtime fan-out without adding external binaries or new dependencies (Decision 44).

Every release workflow run (`.github/workflows/release.yml`) executes the harness and appends the formatted Markdown report table to the GitHub Release notes while continuing to publish **only** the 18 `.nupkg` packages (Rule 37).

## Prerequisites

- PostgreSQL and Redis reachable via `KERN_TEST_POSTGRES_URL` and `KERN_TEST_REDIS_URL` (or `--database-url` / `--redis-url`).
- For self-hosted mode, built frontend assets in `samples/Kern.Playground/wwwroot/build/` (`npm ci && npm run build` inside `samples/Kern.Playground`).

## Running Locally (Self-Hosted 3-Node Cluster)

```bash
export KERN_TEST_POSTGRES_URL="Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern"
export KERN_TEST_REDIS_URL="127.0.0.1:6379"

bash scripts/run-load-test.sh \
  --duration 8 \
  --warmup 1 \
  --concurrency 8 \
  --realtime-clients 4 \
  --queue-jobs 100 \
  --markdown-out ./artifacts/load-test-report.md \
  --json-out ./artifacts/load-test-report.json
```

Self-hosted mode creates an isolated temporary PostgreSQL database (via `KernPostgresTestDatabase`) and isolated Redis key prefix, runs EF Core migrations, boots **two web nodes (`--role web`) + one worker node (`--role worker`)** of `Kern.Playground` on ephemeral loopback ports, executes all four scenarios, and drops the temporary database and Redis prefix on exit.

## Running Against an External Cluster (Aspire or Docker Compose)

Start `samples/Kern.AppHost` or your Docker Compose stack, then pass the web node URLs:

```bash
bash scripts/run-load-test.sh \
  --web-urls http://127.0.0.1:5001,http://127.0.0.1:5002 \
  --database-url "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern" \
  --duration 10 \
  --concurrency 8 \
  --realtime-clients 4 \
  --queue-jobs 100 \
  --markdown-out ./artifacts/load-test-report.md
```

When `--database-url` is omitted in external mode, `queue-throughput` cleanly reports `skipped` with an explicit note instead of failing or assuming DB access.

## Scenarios

| Scenario | What it measures |
| --- | --- |
| `page-loads` | Concurrent `GET /` (Inertia HTML with built Vite manifest tags) and `GET /ssr` (zero-JS Blazor SSR) distributed round-robin across `web-a` and `web-b`. |
| `api-writes` | Concurrent `POST /api/tasks` followed by cross-node `GET /api/tasks?page=1&perPage=10` against the other web node. |
| `queue-throughput` | End-to-end durable queue drain throughput (`jobs/s`), p50/p95/p99 latency, zero failed/dead-lettered jobs, and zero web-node leaks (`--role worker` exclusivity in self-hosted mode). |
| `realtime-fanout` | Concurrent SignalR `HubConnection` clients subscribed to `tasks` on `web-b` receiving live broadcasts triggered by `POST /api/tasks` on `web-a` over Redis Pub/Sub (measuring events/s, delivery ratio, and cross-node latency). |

## CLI Options

| Flag | Default | Constraints |
| --- | --- | --- |
| `--duration <seconds>` | `10` | Integer `1..300` |
| `--warmup <seconds>` | `2` | Integer `0..60` |
| `--concurrency <n>` | `8` | Integer `1..128` |
| `--realtime-clients <n>` | `4` | Integer `1..64` |
| `--queue-jobs <n>` | `100` | Integer `1..5000` |
| `--web-urls <csv>` | *(self-hosted)* | Comma-separated absolute `http://` / `https://` URLs (no credentials, query strings, fragments, or duplicates; max 10) |
| `--database-url <conn>` | `KERN_TEST_POSTGRES_URL` | Required in self-hosted mode; optional in external mode |
| `--redis-url <conn>` | `KERN_TEST_REDIS_URL` | Required in self-hosted mode |
| `--markdown-out <path>` | *(none)* | Output path for Markdown report table |
| `--json-out <path>` | *(none)* | Output path for JSON report (`schemaVersion: 1`) |

Unknown, duplicate, blank, positional, out-of-range, malformed, or oversized (`> 512` chars) arguments are rejected with exit code `1` (Rule 11).

## Privacy & Redaction (Rule 14)

All report outputs (console table, Markdown, JSON) and CLI errors pass through `KernDoctorRedactor`. Connection strings, passwords, bearer/basic tokens, API keys, signing secrets, credentials embedded in URLs, and email addresses are never emitted.

## See Also

- [Local Multi-Node Cluster with .NET Aspire](local-cluster.md)
- [Containers, Roles, and Graceful Drain](deployment.md)
