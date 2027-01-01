# Kern

An opinionated, batteries-included **.NET 11** monolith framework modeled on [Laravel Go](https://github.com/laravel/go-framework).

One binary for web, workers, and CLI. Explicit single-file wiring. Multi-node by default on **PostgreSQL**—with **Blazor SSR** (zero required JS) or **Inertia v3 + React 19**.

## Quick Start

```bash
dotnet tool install -g Kern.Cli
kern new my-app            # Blazor SSR (or add --template inertia)
cd my-app
kern dev
```

Or wire a full stack in one command:

```bash
kern new my-app --with-postgres --with-auth --with-jobs --with-realtime --with-ai
```

## Batteries Included

- **App & UI** — Explicit `Bootstrap/AppOptions.cs` wiring, fail-fast startup validation, Blazor SSR or Inertia v3 + React 19 + Vite, and Roslyn source generators for type-safe routes and TypeScript props (`Kern.Core`, `Kern.Inertia`, `Kern.Generators`).
- **Data & Background Work** — PostgreSQL via EF Core 11, durable multi-node queues (`SKIP LOCKED`), replay-journaled workflows, cluster cron, transactional outbox, and seeders (`Kern.Data`, `Kern.Jobs`).
- **Auth & Security** — Multi-node sessions, OAuth/OIDC, TOTP/passkeys, API tokens, typed roles & permissions, CSP nonces & security headers, and redacted audit trails (`Kern.Auth`).
- **Platform** — SignalR realtime (`LISTEN`/`NOTIFY`), transactional email, S3/local storage, `HybridCache`, distributed rate limiting, AI agents with MCP & durable approvals, OpenTelemetry, and optional Redis backplane (`Kern.Realtime`, `Kern.Mail`, `Kern.Storage`, `Kern.Cache`, `Kern.RateLimiting`, `Kern.AI`, `Kern.Observability`, `Kern.Redis`).
- **Testing & Ops** — Isolated Postgres test harness, fail-closed auth-matrix & Playwright verification (`kern verify`), `/up` & `/ready` probes, graceful drain, and cluster-wide `app:down` / `app:up` (`Kern.Testing`, `Kern.Verify`, `Kern.Cli`).
- **Official Contrib Modules** — Feature- and domain-specific packages with opinionated UIs or vertical domain tables (such as `Kern.Contrib.Admin`) live in [`antosubash/kern-contrib`](https://github.com/antosubash/kern-contrib), keeping `kern` focused on the core framework.

## Developing from Source

Requires **.NET 11** and **Node.js 22** (for `Kern.Playground` Inertia assets).

```bash
dotnet restore
dotnet build --no-restore -warnaserror
dotnet test --no-build
dotnet run --project samples/Kern.Playground
```

## Documentation

- [Getting Started](docs/kern/getting-started.md) — Setup, `kern new`, and project structure
- [CLI Reference](docs/kern/cli.md) — `kern new`, `kern dev`, `kern verify`, and app commands
- [Upgrading](docs/kern/upgrading.md) — Zero-downtime multi-node upgrade guide
- [Benchmarks](docs/kern/benchmarks.md) — Hot-path and cross-framework performance numbers
- [All Guides](docs/kern/) — Full subsystem guides (`data`, `queues`, `workflows`, `events`, `auth`, `realtime`, `ai`, and more)
- [Official Contrib Packages (`kern-contrib`)](https://github.com/antosubash/kern-contrib) — `Kern.Contrib.Admin` and future vertical modules
- Contributing: [RULES.md](RULES.md) · [REVIEW.md](REVIEW.md) · [docs/decisions.md](docs/decisions.md)

## License

MIT