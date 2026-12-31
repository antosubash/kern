# Kern

**Kern** is an opinionated, batteries-included C# 15 / .NET 11 (`net11.0`) monolith framework modeled on [Laravel Go](https://github.com/laravel/go-framework). It pairs ASP.NET Core Minimal APIs, Blazor SSR, Inertia v3, and `Spectre.Console` with explicit wiring, zero-boilerplate defaults, and compile-time safety.

## Core Principles

- **Explicit single-file wiring:** Application services, middleware, routes, and custom commands are configured in one place (`Bootstrap/AppOptions.cs`). All startup configuration errors are collected and reported together before the first request via `KernStartupException`.
- **Single-binary Web + CLI:** `KernApp.RunAsync` starts the HTTP server by default (or with `serve` / `--*` flags) and dispatches built-in and custom `IKernCommand` commands from the same executable.
- **Zero global mutable state:** Framework subsystems (`KernApp`, `KernVite`, `KernCliApp`, `KernTypeRegistrar`) are instance- and scope-bound. Time comes from `TimeProvider`; console output goes through `IAnsiConsole`.
- **Own only the core:** Reuse .NET 11 and ASP.NET Core built-ins directly (`WebApplication`, `IResult`, `AddHealthChecks`/`MapHealthChecks("/up")`, source-generated `AddValidation()`, `JsonUnmappedMemberHandling.Disallow`, `AddRazorComponents()`, `MapStaticAssets()`, and `RazorComponentResult<TComponent>`).
- **Single database target:** PostgreSQL (via EF Core 11 and `Npgsql.EntityFrameworkCore.PostgreSQL` in `Kern.Data`) is the sole supported database until decided otherwise.
- **Dual rendering modes:** Choose native Blazor SSR (semantic HTML, minimal light/dark CSS, zero required JS, zero Node.js) or Inertia v3 with React 19, TypeScript 7, Vite 8, Tailwind 4, and Biome 2 (`Kern.Inertia`).
- **First-class CLI:** The `kern` global tool (`Kern.Cli`) uses `Spectre.Console` and `Spectre.Console.Cli` with strict parsing and passthrough to app commands.
- **Strict quality gates:** `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild=true`, `TreatWarningsAsErrors=true`, `Microsoft.CodeAnalysis.BannedApiAnalyzers` (`BannedSymbols.txt`), strict TypeScript 7, Biome 2 (`--error-on-warnings`), and a hard 600-line cap per non-generated source file.

## Repository Layout

| Path | Description |
| --- | --- |
| `src/Kern.Core/` | `KernApp`, `KernOptions`, `KernRouteOptions`, `KernStartupValidator`, `KernStartupException`, `KernRouteInspector`, `IKernCommand`, and built-in commands (`serve`, `list`, `route:list`). |
| `src/Kern.Data/` | PostgreSQL EF Core 11 integration (`AddKernPostgres<TContext>`, `KernPostgresOptions`, `KernPostgresValidator`, `"postgres"` health check), migration commands (`db:migrate`, `db:status`), and `KernPostgresTestDatabase`. |
| `src/Kern.Jobs/` | Multi-node durable background queues (`AddKernJobs`, `IKernQueue`, `KernQueueWorker`, `PostgresQueueDriver`, `InMemoryQueueDriver`), durable replay-journaled workflows (`IKernWorkflow`, `WorkflowRun`, `IKernWorkflowEngine`, `PostgresWorkflowStore`, `InMemoryWorkflowStore`), node-local `KernTick`, and CLI commands (`queue:work`, `queue:status`, `queue:failed`, `queue:retry`, `workflow:list`, `workflow:status`, `workflow:cancel`). |
| `src/Kern.Mail/` | Multi-node transactional email (`KernMailPackage`, `IKernMailer`, `IMailTransport`, `SendMailJob`, `RazorMailTemplateRenderer`, `SmtpMailTransport`, `HttpApiMailTransport`, `InMemoryMailTransport`) built on `Kern.Jobs`, Blazor SSR `HtmlRenderer`, and MailKit, plus CLI commands (`mail:info`, `mail:test`). |
| `src/Kern.Realtime/` | Multi-node SignalR broadcasting (`AddKernRealtime`, `MapKernRealtime`, `IKernBroadcaster`, `IRealtimeBackplane`, `PostgresRealtimeBackplane`, `InMemoryRealtimeBackplane`) with fail-closed channel authorization. |
| `src/Kern.Auth/` | Multi-node cookie authentication and session revocation (`AddKernAuth`, `UseKernAuth`, `KernAuthPackage`, `IKernSessionManager`, `IAuthSessionStore`, `PostgresAuthSessionStore`, `PostgresDataProtectionKeyRepository`, `InMemoryAuthSessionStore`, `KernRedirectValidator`) with cross-node SignalR revocation and CLI commands (`auth:sessions`, `auth:revoke`, `auth:prune`). |
| `src/Kern.AI/` | Multi-node AI agent orchestration (`AddKernAI`, `IKernAgentRegistry`, `IAgentSessionStore`, `PostgresAgentSessionStore`, `InMemoryAgentSessionStore`, `WorkflowRun.RunAgentAsync`, `KernFrameworkTools`, `KernHostedTools`, `KernMcpToolProvider`, `ScriptedChatClient`) and CLI commands (`ai:agents`, `ai:tools`, `ai:sessions`). |
| `src/Kern.Observability/` | OpenTelemetry integration (`KernObservabilityPackage`, `KernObservabilityOptions`, `KernObservabilityValidator`, OTLP export, ASP.NET Core / HttpClient / Runtime / Npgsql instrumentation) over zero-dependency `KernDiagnostics` sources and meters, plus `telemetry:info`. |
| `src/Kern.Cache/` | Multi-node caching (`KernCachePackage`, `KernCacheOptions`, `KernCacheValidator`, `IKernCacheStore`, `PostgresCacheStore`, `InMemoryCacheStore`) over .NET 11 `HybridCache` and `IDistributedCache`, plus CLI commands (`cache:stats`, `cache:prune`, `cache:clear`). |
| `src/Kern.RateLimiting/` | Multi-node rate limiting (`KernRateLimitingPackage`, `KernRateLimitingOptions`, `KernRateLimitingValidator`, `KernRateLimitPartition`, `IRateLimitStore`, `PostgresRateLimitStore`, `InMemoryRateLimitStore`, `DistributedFixedWindowRateLimiter`) over ASP.NET Core `RateLimiter`, plus CLI commands (`ratelimit:list`, `ratelimit:reset`, `ratelimit:prune`). |
| `src/Kern.Storage/` | Multi-node object and file storage (`KernStoragePackage`, `IKernStorage`, `KernStorageOptions`, `KernStorageValidator`, `KernStorageHealthCheck`, `S3Storage`, `LocalFileStorage`, `InMemoryStorage`) with streaming upload/download, signed URLs, strict validation, and CLI commands (`storage:info`, `storage:check`). |
| `src/Kern.Redis/` | Optional Redis backplane drivers (`KernRedisPackage`, `KernRedisOptions`, `KernRedisValidator`, `KernRedisHealthCheck`, `RedisRealtimeBackplane`, `RedisCacheStore`, `RedisRateLimitStore`, `RedisAuthSessionStore`) over `StackExchange.Redis`. |
| `src/Kern.Admin/` | Fail-closed zero-JS Blazor SSR operational dashboard (`KernAdminPackage`, `KernAdminOptions`, `KernAdminValidator`, `KernAdminRedactor`, `KernAdminSnapshotService`, `/vendor/kern-admin/` assets) built on shared Rule 16 UI primitives (`Kern.Core.UI`, `/vendor/kern-ui/`). |
| `src/Kern.Inertia/` | Inertia v3 protocol (`Inertia`, `InertiaProp`, `InertiaProps`, `KernInertiaMiddleware`, `KernInertiaOptions`, `KernInertiaExtensions`, `KernPropsAttribute`) and Vite integration (`KernVite`, `KernViteOptions`). |
| `src/Kern.Generators/` | Roslyn `IIncrementalGenerator` (`netstandard2.0`) emitting strict TypeScript interfaces and `KERN001` diagnostics from `[KernProps]` types. |
| `src/Kern.Testing/` | Test-runner-agnostic integration testing helpers (`KernTestApp<TEntryPoint>`, `KernTestAppOptions`, `KernAssertionException`, `FakeTimeProvider`, isolated PostgreSQL via `KernPostgresTestDatabase`, `ActingAsAsync`, `Mail`/`Jobs`/`Storage`/`Realtime` assertions, and Inertia response assertions). |
| `src/Kern.Verify/` | Deterministic verification framework (`KernVerifyPackage`, `IKernVerifier`, built-in framework verifiers, fail-closed endpoint auth & role matrix, declarative `*.verify.json` specs, and headless Playwright UI checks) plus `verify`. |
| `src/Kern.Cli/` | The `kern` `dotnet tool` (`kern new`, `kern dev`, `kern info`, `kern verify`, and passthrough runner) powered by `Spectre.Console.Cli`. |
| `samples/Kern.Playground/` | Reference monolith exercising Kern conventions and frontend tooling. |
| `tests/Kern.Tests/` | Unit, protocol, CLI, and integration tests. |
| `docs/kern/` | Framework guides matched to the implemented APIs. |
| `docs/decisions.md` | Architecture decisions, approved packages, and rejected ideas. |
| `changelog.d/` | Per-change changelog fragments joined at release. |

## Quickstart Commands

### .NET (repository root)

```bash
dotnet restore
dotnet build --no-restore -warnaserror
dotnet format --verify-no-changes
dotnet test --no-build
```

Run the playground server, inspect its routes, or run the CLI tool from source:

```bash
dotnet run --project samples/Kern.Playground
dotnet run --project samples/Kern.Playground -- route:list
dotnet run --project src/Kern.Cli -- info
```

### Frontend (`samples/Kern.Playground`)

```bash
npm ci
npm run types:check
npm run build
```

## Documentation

### Framework Guides

- [Getting Started](docs/kern/getting-started.md) — SDK setup, `kern new`, project structure, `Bootstrap/AppOptions.cs`, and running locally.
- [Routing & Blazor SSR](docs/kern/routing-and-ssr.md) — `KernOptions`, `KernApp`, startup validation, health checks, strict JSON validation, route inspection, custom commands, and `RazorComponentResult<TComponent>`.
- [PostgreSQL Data Layer](docs/kern/data.md) — `AddKernPostgres<TContext>`, `KernPostgresOptions`, fail-fast secret-safe validation, `"postgres"` health check, `db:migrate` / `db:status`, and `KernPostgresTestDatabase`.
- [EF Core Entity Conventions](docs/kern/entity-conventions.md) — `ITimestampedEntity` (`TimeProvider`), `ISoftDeletable` (`ForceRemove`/`Restore` + query filters), PostgreSQL `xmin` `IConcurrencyEntity`, and `HandleConcurrencyConflicts()` `409 Conflict` mapping.
- [Durable Background Queues & Ticks](docs/kern/queues.md) — Multi-node `FOR UPDATE SKIP LOCKED` queue architecture, `lease_token` fencing, `AddKernJobs`, `IKernQueue`, `KernQueueWorker`, `KernTick`, queue CLI commands, and resilience testing.
- [Durable Multi-Node Workflows](docs/kern/workflows.md) — Replay-journaled workflows over `KernQueueWorker`, `IKernWorkflow`, `WorkflowRun` (`DoAsync`, `StepAsync<T>`, `SleepAsync`, `SleepUntilAsync`, `WaitForAsync<T>`), `IKernWorkflowEngine`, PostgreSQL schema and fenced leases, and `workflow:list` / `workflow:status` / `workflow:cancel` commands.
- [Domain Events & Queued Listeners](docs/kern/events.md) — Typed domain events (`KernEventsPackage`, `IKernEventDispatcher`), polymorphic interface listeners, queued listeners over `Kern.Jobs`, transactional outbox dispatch (`IKernTransactionalEventDispatcher`), `event:list`, `kern make:event` / `make:listener`, and `KernTestApp.Events`.
- [Transactional Email](docs/kern/mail.md) — `KernMailPackage`, `IKernMailer`, Razor/Blazor SSR `HtmlRenderer` templates with plain-text fallback, default queued dispatch via `Kern.Jobs`, `MailKit` SMTP + `IHttpClientFactory` HTTP API + `InMemoryMailTransport` drivers, Rule 14 redaction, and `mail:info` / `mail:test` commands.
- [Multi-Node Realtime & Broadcasting](docs/kern/realtime.md) — SignalR hub, `IRealtimeBackplane` (`LISTEN`/`NOTIFY` and in-memory drivers), fail-closed channel authorization, `IKernBroadcaster`, and the Inertia `.Live()` prop bridge.
- [Multi-Node Authentication & Sessions](docs/kern/auth.md) — Stateless cookie auth (`ITicketStore` with SHA-256 session key hashes), PostgreSQL Data Protection key ring, Rule 16 expired-login responses, cross-node SignalR revocation, and `Kern.Playground` auth reference.
- [AI Agents, Tools, MCP & Durable Approvals](docs/kern/ai.md) — `AddKernAI`, `KernFrameworkTools`, `KernHostedTools`, `KernMcpToolProvider`, `WorkflowRun.RunAgentAsync`, PostgreSQL session store, and the `Kern.Playground` Task Assistant reference example.
- [Observability & OpenTelemetry](docs/kern/observability.md) — Zero-dependency `KernDiagnostics` sources and meters, `KernObservabilityPackage`, OTLP export, Rule 14 telemetry redaction, and `telemetry:info`.
- [Multi-Node Caching](docs/kern/cache.md) — `HybridCache` L1 + PostgreSQL `kern_cache_entries` L2 store (`KernCachePackage`, `IKernCacheStore`, `PostgresCacheStore`, `InMemoryCacheStore`), stampede protection, and `cache:stats` / `cache:prune` / `cache:clear`.
- [Multi-Node Output Caching & ETag](docs/kern/output-caching.md) — ASP.NET Core `IOutputCacheStore` over `IKernCacheStore` (PostgreSQL/Redis), O(1) epoch tag eviction (`cache:evict`), and `WithWeakETag()` `304 Not Modified` filter.
- [Multi-Node Rate Limiting](docs/kern/rate-limiting.md) — ASP.NET Core `RateLimiter` over PostgreSQL `kern_rate_limits` (`KernRateLimitingPackage`, `KernRateLimitPartition`, `PostgresRateLimitStore`, `InMemoryRateLimitStore`), redacted `429` responses, and `ratelimit:list` / `ratelimit:reset` / `ratelimit:prune`.
- [Object & File Storage](docs/kern/storage.md) — `KernStoragePackage`, `IKernStorage`, streaming upload/download, signed URLs, strict key/MIME/size validation, `S3Storage` / `LocalFileStorage` / `InMemoryStorage`, and `storage:info` / `storage:check` commands.
- [Safe Streaming Data Exports](docs/kern/exports.md) — Constant-memory `IAsyncEnumerable<T>` CSV & NDJSON streaming results (`KernExportResults`) with formula-injection neutralization, compile-time column allowlists, and `IKernStorage` background exports.
- [Redis Backplane Drivers](docs/kern/redis.md) — Optional `StackExchange.Redis` backplane drivers (`KernRedisPackage`, `RedisRealtimeBackplane`, `RedisCacheStore`, `RedisRateLimitStore`, `RedisAuthSessionStore`, `KernRedisHealthCheck`) for high-throughput clusters.
- [Inertia v3 & Vite](docs/kern/inertia.md) — Middleware, `Inertia.Render`, composable `InertiaProp`, dotted-key shared prop merging, protocol details, and `KernVite`.
- [TypeScript Props Generator](docs/kern/generators.md) — `[KernProps]`, type-mapping table, `KERN001` strict error diagnostic, and `KernGeneratedTypeScriptProps`.
- [Packages & Extensibility](docs/kern/packages.md) — `IKernPackage`, `KernPackageRegistrar`, `Builder<T>()` cross-package extensibility, first-party subsystem packages, vendor assets, and package testing.
- [Testing Helpers (`Kern.Testing`)](docs/kern/testing.md) — `KernTestApp<TEntryPoint>`, isolated PostgreSQL databases, `FakeTimeProvider`, provider-agnostic `ActingAsAsync`, fake assertions (`Mail`, `Jobs`, `Storage`, `Realtime`), and Inertia response assertions.
- [Verification Framework](docs/kern/verification.md) — `KernVerifyPackage`, built-in framework verifiers, fail-closed auth & role matrix, declarative `*.verify.json` specs, headless Playwright UI verification, and `kern verify`.
- [Shared UI Conventions (Rule 16)](docs/kern/ui-conventions.md) — Shared light/dark CSS tokens (`/vendor/kern-ui/kern-ui.css`), breakpoints, touch targets, `KernUiContext` culture & time zones, expired logins, and `KernConflictProblem` `409` responses.
- [Localization & Culture Resolution](docs/kern/localization.md) — Fail-closed `SupportedCultures` allowlist, `KernLocalizationPackage`, lock-free `FrozenDictionary` `IKernLocalizer`, `KernUiContext` sync, and `ShareTranslations()` for Inertia.
- [HTTP Security Headers, CSP Nonces & Strict CORS](docs/kern/security-headers.md) — Fail-closed security headers (`KernSecurityPackage`), per-request 128-bit CSPRNG CSP nonces for Blazor SSR and Inertia/Vite, strict CORS startup validation, and `framework:security-headers` verification.
- [Operational Dashboard (`Kern.Admin`)](docs/kern/admin.md) — Fail-closed zero-JS Blazor SSR ops dashboard, redacted JSON snapshot, CSRF-protected safe actions, Rule 14 redaction, and asset overrides.
- [Multi-Node Audit Trail](docs/kern/audit.md) — Append-only PostgreSQL `kern_audit_events` store, SHA-256 actor/resource hashing, Rule 14 metadata redaction, opt-in allowlisted EF Core interceptor, `ScheduleAuditPrune`, and `audit:list` / `audit:prune` commands.
- [Cluster-Wide Maintenance Mode](docs/kern/maintenance.md) — Multi-node `app:down` / `app:up` over PostgreSQL or Redis, zero-allocation inactive fast path, always-on `/up` & `/ready` probes, policy and `--secret-stdin` bypasses, optional `--pause-workers`, and `Kern.Admin` banner.
- [Signed URLs & Temporary Action Links](docs/kern/signed-urls.md) — Multi-node HMAC-SHA256 / Data Protection signed URLs (`KernSigningPackage`, `IKernUrlSigner`), key rotation, `RequireValidSignature()` endpoint filter, and `IIdempotencyStore` single-use replay protection.
- [CLI Reference](docs/kern/cli.md) — `kern new`, `kern dev`, `kern info`, `kern verify`, command passthrough, strict parsing, and `Spectre.Console` design.
- [Upgrading](docs/kern/upgrading.md) — Zero-downtime multi-node upgrade guide covering PostgreSQL backups, Data Protection key preservation, additive migrations, idempotent subsystem schemas, worker draining, rolling web deploys, and post-upgrade verification.
- [Benchmarks](docs/kern/benchmarks.md) — Reproducible hot-path benchmark suite (`KERN_BENCH_ITERATIONS`), environment variables, methodology, and baseline latency/throughput results across `Kern.Playground`, `PostgreSQL`, `Redis`, and `S3Storage`.

### Contributor References

- [RULES.md](RULES.md) — Numbered rulebook for scope, design, tests, reviews, and language standards.
- [REVIEW.md](REVIEW.md) — Pull request review criteria and UI verification checklist.
- [AGENTS.md](AGENTS.md) — Repository instructions for coding agents.
- [docs/decisions.md](docs/decisions.md) — Architecture decisions, approved packages, and rejected ideas.