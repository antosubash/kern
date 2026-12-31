# Architecture & Package Decisions

Record every architectural decision, approved package (Rule 6), and rejected idea (Rule 36) here with the reason. Read this file before proposing a change.

## Architectural Decisions

### 1. Model Kern on Laravel Go (`laravel/go-framework`), idiomatic to .NET 11
- **Decision:** Mirror Laravel Go's explicit single-file wiring (`Bootstrap/AppOptions.cs`), single-binary Web+CLI runner (`KernApp.RunAsync`), resource-oriented handlers (`Handlers/`), Inertia v3 composable `InertiaProp` API, Vite integration, and version-matched agent documentation (`AGENTS.md`, `docs/kern/`).
- **Reason:** Keeps the framework readable, predictable for humans and coding agents, and free of hidden magic or runtime reflection scanning.

### 2. Own only the core; reuse .NET 11 / ASP.NET Core built-ins (Rules 5 & 8)
- **Decision:** Build directly on ASP.NET Core Minimal APIs (`WebApplication`, `IResult`, `EndpointDataSource`), `AddHealthChecks()`/`MapHealthChecks("/up")`, source-generated `AddValidation()` + `JsonUnmappedMemberHandling.Disallow` + `Sometimes<T>` (for partial `PATCH` payloads), `AddRazorComponents()`, `MapStaticAssets()`, and `RazorComponentResult<TComponent>`.
- **Rejected ideas:**
  - *Custom validation engine (`KernValidationErrors` / `KernResults.Fail`):* Replaced by ASP.NET Core's built-in `AddValidation()` and `ValidationProblemDetails`.
  - *Custom `/up` health handler:* Replaced by `MapHealthChecks("/up")`.
  - *`KernResults.Page<T>()` rename-wrapper:* Handlers return `new RazorComponentResult<TComponent>(...)` directly.
  - *`Sometimes<T>` in initial core (superseded):* Deferred until a real `PATCH` handler in `samples/Kern.Playground` needed it (Rules 2 & 3). Now implemented in `Kern.Core` (`Sometimes<T>`, `SometimesJsonConverterFactory`, `SometimesValidatableInfoResolver`) with `Kern.Generators` optional TypeScript property support (`prop?: T`) to back `PATCH /api/tasks/{id}` in `samples/Kern.Playground` while preserving `JsonUnmappedMemberHandling.Disallow` (Rule 11).

### 3. Single database: PostgreSQL (Rule 4)
- **Decision:** PostgreSQL via EF Core 11 and `Npgsql.EntityFrameworkCore.PostgreSQL` (added in the data phase) is the sole supported database until the maintainer decides to add a second.
- **Rejected idea:** SQLite default. Maintainer explicitly chose PostgreSQL.

### 4. Dual rendering modes: Blazor SSR (minimal JS & CSS) and Inertia v3
- **Decision:** Support both native Blazor SSR (`RazorComponentResult<TComponent>`, semantic HTML, minimal light/dark CSS, zero required JS, no Node.js required) and Inertia v3 + React 19 + Vite 8 (`Kern.Inertia`).
- **Reason:** Apps that do not need a JS SPA stay ultra-light with zero Node toolchain; rich interactive apps get full Inertia v3 DX without a separate REST API layer.

### 5. Zero global mutable state & aggregate startup validation (Rules 9 & 10)
- **Decision:** Every subsystem (`KernApp`, `KernVite`, `KernCliApp`, `PlaygroundTaskStore`) is instance/scope-bound. Framework code uses `TimeProvider` and injected `IAnsiConsole`. Startup validation collects and reports all configuration/wiring errors at once before Kestrel binds.

### 6. Strict linting, banned APIs, and hard 600-line file cap
- **Decision:** Target `net11.0` (C# 15) with `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild=true`, `TreatWarningsAsErrors=true`, `Microsoft.CodeAnalysis.BannedApiAnalyzers` (`BannedSymbols.txt`), strict TypeScript 7, strict Biome 2 (`--error-on-warnings`), and a hard 600-line cap enforced by `Directory.Build.targets` and `scripts/check-file-lines.sh`.

## Approved Packages (Rule 6)

All packages are widely used, actively released within the last 12 months, and permissively licensed.

### NuGet (`Directory.Packages.props`)

| Package | Version | License | Purpose |
| --- | --- | --- | --- |
| `AWSSDK.S3` | `4.1.100.3` | Apache-2.0 | Official AWS S3 client supporting AWS S3, Cloudflare R2, MinIO, DigitalOcean Spaces, and SigV4 presigned URLs (`Kern.Storage`) |
| `Spectre.Console` | `0.58.0` | MIT | Rich terminal tables, panels, trees, and spinners (`Kern.Core`, `Kern.Cli`) |
| `Spectre.Console.Cli` | `0.58.0` | MIT | Strictly parsed CLI commands with DI and `IAnsiConsole` injection (`Kern.Cli`) |
| `Spectre.Console.Testing` | `0.58.0` | MIT | In-memory `TestConsole` for deterministic CLI tests (`Kern.Tests`) |
| `Microsoft.CodeAnalysis.BannedApiAnalyzers` | `5.6.0` | MIT | Enforces `BannedSymbols.txt` (async-only, `TimeProvider`, `IHttpClientFactory`) |
| `Microsoft.AspNetCore.Authentication.OpenIdConnect` | `11.0.1` | MIT | Official ASP.NET Core OpenID Connect authentication handler for external OIDC sign-in (`Kern.Auth`) |
| `Microsoft.Bcl.Cryptography` | `11.0.1` | MIT | Pins the transitive cryptography dependency of `OpenIdConnect` to 11.0.1 to remediate GHSA-jhxf-6qff-p2jg (`Kern.Auth`) |
| `Microsoft.AspNetCore.Mvc.Testing` | `11.0.1` | MIT | `WebApplicationFactory` integration testing (`Kern.Tests`) |
| `Microsoft.Extensions.TimeProvider.Testing` | `11.1.0` | MIT | `FakeTimeProvider` for deterministic time-based tests (`Kern.Tests`) |
| `Microsoft.NET.Test.Sdk` | `18.13.0` | MIT | Test host runner (`Kern.Tests`) |
| `xunit.v3` | `4.0.4` | Apache-2.0 | Unit and integration test framework (`Kern.Tests`) |
| `xunit.runner.visualstudio` | `4.0.2` | Apache-2.0 | Test runner integration (`Kern.Tests`) |
| `coverlet.collector` | `10.1.1` | MIT | Code coverage collector (`Kern.Tests`) |
| `Cronos` | `0.13.0` | MIT | Standard 5-field cron expression parsing and DST-aware IANA timezone next-occurrence calculation (`Kern.Jobs`) |
| `Microsoft.EntityFrameworkCore` | `11.0.1` | MIT | ORM and migrations foundation (`Kern.Data`) |
| `Microsoft.EntityFrameworkCore.Design` | `11.0.1` | MIT | EF Core migration scaffolding tooling (`Kern.Playground`) |
| `Npgsql.EntityFrameworkCore.PostgreSQL` | `11.0.0` | PostgreSQL / MIT | PostgreSQL provider for EF Core 11 (`Kern.Data`) |
| `Microsoft.CodeAnalysis.CSharp` | `5.12.0` | MIT | Roslyn incremental source generator API matching .NET SDK `11.0.101` compiler `5.12.0.0` (`Kern.Generators`, `Kern.Tests`) |
| `Microsoft.AspNetCore.SignalR.Client` | `11.0.1` | MIT | End-to-end SignalR hub client testing (`Kern.Tests` only) |
| `Microsoft.AspNetCore.TestHost` | `11.0.1` | MIT | Zero-port in-process HTTP verification host (`Kern.Verify`) |
| `Microsoft.Playwright` | `1.66.1` | MIT | Headless Chromium UI verification across viewports and themes (`Kern.Verify`) |
| `Microsoft.Agents.AI` | `1.29.0` | MIT | Agent abstraction (`AIAgent`, `AgentSession` serialization) (`Kern.AI`) |
| `Microsoft.Extensions.AI` | `11.1.0` | MIT | Unified `IChatClient`, `IEmbeddingGenerator`, `AITool`, `ApprovalRequiredAIFunction`, and hosted tools (`Kern.AI`) |
| `Microsoft.Extensions.Caching.Hybrid` | `11.1.0` | MIT | L1 + L2 `HybridCache` with stampede protection, serialization, and tag invalidation (`Kern.Cache`) |
| `ModelContextProtocol.Core` | `2.5.0` | MIT | Official MCP C# SDK client transports and `McpClientTool` discovery (`Kern.AI`) |
| `Npgsql.OpenTelemetry` | `11.0.0` | PostgreSQL | PostgreSQL command tracing for Npgsql (`Kern.Observability`) |
| `OpenTelemetry.Exporter.OpenTelemetryProtocol` | `1.22.0` | Apache-2.0 | Standard OTLP trace, metric, and log exporter (`Kern.Observability`) |
| `OpenTelemetry.Extensions.Hosting` | `1.22.0` | Apache-2.0 | OpenTelemetry DI and hosted SDK lifecycle integration (`Kern.Observability`) |
| `OpenTelemetry.Instrumentation.AspNetCore` | `1.22.0` | Apache-2.0 | ASP.NET Core HTTP server tracing and metrics (`Kern.Observability`) |
| `OpenTelemetry.Instrumentation.Http` | `1.22.0` | Apache-2.0 | Outbound `HttpClient` tracing and metrics (`Kern.Observability`) |
| `OpenTelemetry.Instrumentation.Runtime` | `1.22.0` | Apache-2.0 | .NET runtime GC, thread pool, and memory metrics (`Kern.Observability`) |
| `MailKit` | `5.2.1` | MIT | Production async SMTP client and RFC 5322 MIME parsing/formatting (`Kern.Mail`) |
| `StackExchange.Redis` | `3.6.0` | MIT | Multiplexed async/sync Redis client powering optional Pub/Sub, cache, rate-limiting, and auth session drivers (`Kern.Redis`) |

*Rejected NuGet package:* `System.CommandLine` — replaced by `Spectre.Console.Cli` per maintainer preference for a first-class terminal UX.

### 7. Phase 2: Native EF Core 11 + Npgsql & Roslyn `IIncrementalGenerator`
- **Decision (`Kern.Data`):** Wrap only startup validation (`KernPostgresValidator`), safe `/up` connectivity health checks (never leaking connection strings or passwords — Rule 14), `db:migrate`/`db:status` console commands, and isolated per-test-process databases (`KernPostgresTestDatabase` — Rule 21). Use EF Core 11 `DbContext` and migrations directly with no custom ORM or rename-wrapper (Rules 5 & 8).
- **Decision (`Kern.Generators`):** Emit compile-time TypeScript `.d.ts` definitions from `[KernProps]` types via `IIncrementalGenerator` (`KernGeneratedTypeScriptProps.Content` and `.Interfaces`), refusing unsupported types with diagnostic `KERN001` instead of silently emitting `any` (Rule 11).
- **Decision (Testing):** Keep a shared `TaskRepositoryContractTests` suite passing against both `InMemoryTaskRepository` and `PostgresTaskRepository` (Rule 19).

### 8. Multi-node by default
- **Decision:** Every Kern subsystem must scale horizontally across multiple web and worker machines by default — stateless nodes, zero sticky sessions, zero assumptions that state lives in one process's memory.
- **PostgreSQL coordination baseline:** Durable queues and workflows coordinate through PostgreSQL using atomic `FOR UPDATE SKIP LOCKED` batch claims, per-claim `lease_token` fencing (so stale workers cannot heartbeat/ack/fail reclaimed jobs), authoritative database clocks in production (with `TimeProvider` overrides in tests), partial claim indexes (`WHERE reserved_until IS NULL`) with immediate delete on completion, HOT/autovacuum tuning (`fillfactor = 80`, aggressive vacuum/analyze scale factors), and one claimer loop per worker process feeding a bounded `Channel<T>`.
- **Pluggable drivers & test fakes:** Cross-node subsystems sit behind driver interfaces (`IQueueDriver`, `IWorkflowStore`, etc.) so external backplanes (Redis, NATS, SQS, SignalR backplane) can drop in without changing application code. In-memory implementations exist strictly for unit tests and zero-config local development.

### 9. Phase 3: Lean `Kern.Jobs` over third-party queue/workflow engines (Rules 5, 6 & 36)
- **Decision:** Implement `src/Kern.Jobs` directly on `Kern.Core`, `Kern.Data`, `Npgsql`, `System.Threading.Channels`, `PeriodicTimer`, `TimeProvider`, and `System.Text.Json` with zero new external NuGet packages.
- **Rejected packages:**
  - *`Hangfire.Core` / `Hangfire.PostgreSql`:* LGPL-3.0 license, static `JobStorage.Current` global state (violates Rule 9), reflection-based expression serialization, and no replay-journaled multi-day workflows with typed external tokens.
  - *`Temporalio`:* Requires a separate Temporal server cluster (violates the single-machine local dev requirement and Laravel Go's unified queue-worker model).
  - *`WolverineFx`:* Full messaging/CQRS host competing with Kern's explicit `Bootstrap/AppOptions.cs` + Minimal APIs; lacks Laravel Go's replay-journaled workflow model.
  - *`TickerQ`:* Cron/time scheduler rather than a unified durable queue + replay-journaled workflow engine; .NET 11 `PeriodicTimer` already covers repeating node-local ticks.

### 10. Phase 3 (PR #7): Replay-journaled workflows over `Kern.Jobs` (Rules 5, 6 & 36)
- **Decision:** Build durable multi-day workflows inside `src/Kern.Jobs/Workflows/` directly on top of the existing `IQueueDriver` workers (`WorkflowAdvanceJob`) and a pluggable `IWorkflowStore` (`PostgresWorkflowStore` + `InMemoryWorkflowStore`). Steps replay deterministically from an append-only step journal (`kern_workflow_steps`), run mutations are fenced by per-lease `lease_token`, sleeps and wait timeouts schedule delayed `WorkflowAdvanceJob` entries with deduplication keys, and external tokens resolve atomically with `FOR UPDATE`.
- **Rejected packages:**
  - *`Elsa`:* Heavy designer/activity runtime duplicating ASP.NET Core DI, routing, and persistence conventions instead of plain C# async handlers.
  - *`DurableTask` / `Temporalio`:* Require separate storage hubs or external server clusters, conflicting with Kern's single-database PostgreSQL monolith baseline.

### 11. Phase 4 (PR #9): ASP.NET Core SignalR + PostgreSQL `LISTEN`/`NOTIFY` backplane (Rules 4, 5, 6, 8 & Multi-Node Defaults)
- **Decision:** Build `src/Kern.Realtime` directly on ASP.NET Core SignalR (`AddSignalR()`, `Hub`, `IHubContext<THub>`, `MapHub`) with zero custom WebSocket server code and zero new runtime NuGet packages. Route cross-node fanout through a pluggable `IRealtimeBackplane` interface defaulting to `PostgresRealtimeBackplane` (`pg_notify` + one dedicated non-pooled auto-reconnecting `LISTEN` connection per web node, rejecting envelopes over 7,000 bytes by default), with `InMemoryRealtimeBackplane` for tests and zero-config local development. Enforce fail-closed channel registration and parameterized authorization in `KernRealtimeHub`.
- **Rejected ideas:**
  - *Custom WebSocket server:* Duplicates ASP.NET Core SignalR (Rules 5 & 8).
  - *Mandatory Redis backplane:* Adds an extra infrastructure dependency for local dev and small multi-node clusters; Redis or Azure SignalR Service can plug into `IRealtimeBackplane` later without changing application code.
  - *Implicit/wildcard channel subscription:* Violates fail-closed security and Rule 11; every channel must be explicitly registered as public or authorized.

### 12. Phase 5 (PR #11): `Microsoft.Extensions.AI` + `Microsoft.Agents.AI` core, built-in framework tools & MCP (Option B)
- **Decision:** Build `src/Kern.AI` on `Microsoft.Extensions.AI` `11.1.0` (`IChatClient`, `IEmbeddingGenerator`, `AIFunctionFactory`, `ApprovalRequiredAIFunction`, `ToolApprovalRequestContent`/`ToolApprovalResponseContent`, hosted tools) and `Microsoft.Agents.AI` `1.29.0` core (`AIAgent`, `AgentSession` serialization), plus `ModelContextProtocol.Core` `2.5.0` for MCP client tool discovery (`HttpClientTransport` via `IHttpClientFactory`, `StdioClientTransport`, and custom `IClientTransport` factories). Persist `AgentSession` state in a multi-node PostgreSQL table (`kern_agent_sessions` with optimistic `version` CAS, lock-free `to_regclass` DDL fast-path, and `InMemoryAgentSessionStore` fake for tests). Bridge human-in-the-loop tool approvals directly onto `Kern.Jobs.Workflows` (`WorkflowRun.RunAgentAsync`). Ship ready-made `KernFrameworkTools` covering routing, queues, workflows, and realtime (read-only by default; mutations approval-gated by default; raw payloads/secrets omitted).
- **Rejected packages & ideas:**
  - *`Microsoft.Agents.AI.Workflows`:* Would create a second workflow runtime competing with Kern's PostgreSQL replay-journaled `Kern.Jobs.Workflows`.
  - *Custom LLM client or custom MCP client:* Duplicates `Microsoft.Extensions.AI` and `ModelContextProtocol.Core` (Rules 5 & 8).
  - *Auto-executing remote MCP tools without approval:* Safe default sets `RequireApproval = true` so remote MCP tools wrap in `ApprovalRequiredAIFunction` unless explicitly added to `AutoApprovedTools`.

### 13. Explicit compile-time package extensibility (`IKernPackage` & `KernPackageRegistrar`)
- **Decision:** Model framework extensibility on Laravel Go's `laravel.Package` + `laravel.Registrar` + `Builder[T]` pattern. Keep `IKernPackage`, `KernPackageRegistrar`, `KernPackagePipeline`, and `/vendor/<namespace>/` asset serving (on ASP.NET Core's `CompositeFileProvider` + `StaticFileMiddleware` with `wwwroot/vendor/<namespace>/` overrides) inside `Kern.Core` with zero references to subsystem assemblies (Rule 5). Wrap first-party subsystems (`KernPostgresPackage<TContext>`, `KernJobsPackage`, `KernRealtimePackage`, `KernInertiaPackage`) as `IKernPackage` implementations and expose order-independent `KernPackageRegistrar` extension methods backed by `app.Builder<T>()` (`app.Jobs(...)`, `app.Realtime(...)`, `app.ShareInertiaProps(...)`).
- **Rejected ideas:**
  - *Runtime assembly/reflection plugin scanning (`Assembly.GetTypes()` / `AssemblyLoadContext`):* Violates explicit single-file wiring (Rule 10), complicates AOT/trimming and multi-node determinism, and hides startup failures until runtime.
  - *Coupling `Kern.Core` to `Kern.Jobs` / `Kern.Realtime` / `Kern.Data`:* Violates Rule 5 ("Own only the core"); `app.Builder<T>()` + C# extension methods achieve the same unified registrar DX with zero core-to-subsystem dependencies.

### 14. Phase 6 (PR #14): Multi-node Auth, Sessions, Data Protection & SignalR Revocation
- **Decision:** Build `src/Kern.Auth` directly on `Microsoft.AspNetCore.App` (`net11.0`) with **zero new NuGet packages**: Cookie Authentication + `ITicketStore` (`KernAuthTicketStore`), `IXmlRepository` (`PostgresDataProtectionKeyRepository` using synchronous ADO.NET to avoid sync-over-async), `TicketSerializer.Default`, and ASP.NET Core `Authorization`. Cookies carry an opaque random 64-hex-char session key; `kern_auth_sessions` stores only `SHA-256(sessionKey)` and a non-secret UUID `id` (`"kern:sid"` claim). Sign-in stamps a fresh `"kern:sid"` to prevent session fixation. Sign-out and revocation publish internal control events on `_kern:control` via `IKernRealtimeRevoker` and `IRealtimeBackplane` so every web node aborts live SignalR connections belonging to the revoked session or user (Rule 15). Expired-login handling returns `401` for API paths, `409` + `X-Inertia-Location: {LoginPath}?expired=1` for Inertia requests, and `302` to `{LoginPath}?returnUrl=...` for HTML navigation (Rule 16).
- **Rejected packages & ideas:**
  - *`Microsoft.AspNetCore.DataProtection.EntityFrameworkCore`:* Unnecessary EF Core package dependency and schema churn for a 3-column key table; a lean synchronous `IXmlRepository` over Npgsql avoids extra packages and matches `Kern.Jobs`/`Kern.AI` lock-free DDL fast-path conventions.
  - *Custom password hashing or token signing:* Use ASP.NET Core `PasswordHasher<TUser>` and Data Protection directly (Rules 5 & 8).
  - *Sticky sessions or node-local `IMemoryCache` ticket stores:* Violate multi-node defaults (Rule 9).

### 15. Phase 7 (PR #16): Zero-dependency KernDiagnostics & OpenTelemetry SDK package (Rules 5, 6, 8 & 14)
- **Decision:** Keep shared `ActivitySource` and `Meter` descriptors inside `Kern.Core` (`KernDiagnostics`) using only `System.Diagnostics` and `System.Diagnostics.Metrics` with zero external NuGet dependencies, so every subsystem (`Kern.Jobs`, `Kern.Workflows`, `Kern.Realtime`, `Kern.AI`, `Kern.Auth`, `Kern.Cache`, `Kern.RateLimiting`) emits OpenTelemetry-compatible traces and metrics regardless of whether an exporter SDK is installed. Ship `src/Kern.Observability` (`KernObservabilityPackage`, `KernObservabilityOptions`, `KernObservabilityValidator`, `telemetry:info`) as an opt-in package built directly on official OpenTelemetry SDK packages (`OpenTelemetry.Extensions.Hosting` `1.22.0`, `OpenTelemetry.Instrumentation.AspNetCore` `1.22.0`, `OpenTelemetry.Instrumentation.Http` `1.22.0`, `OpenTelemetry.Instrumentation.Runtime` `1.22.0`, `OpenTelemetry.Exporter.OpenTelemetryProtocol` `1.22.0`, and `Npgsql.OpenTelemetry` `11.0.0` — all Apache-2.0 / PostgreSQL licensed, widely used, and actively released). Keep spans and metrics strictly redacted (Rule 14): no prompts, payloads, tokens, session IDs, user IDs, emails, URI userinfo/queries, or exception messages; realtime channel tags emit only the static prefix via `KernDiagnostics.GetChannelPrefix`.
- **Rejected packages & ideas:**
  - *Custom trace, metric, or log exporters:* Duplicates standard OpenTelemetry Protocol (OTLP) and .NET SDK primitives (Rules 5 & 8).
  - *Pulling OpenTelemetry SDK packages into `Kern.Core`:* Forces heavyweight exporter dependencies onto minimal apps and unit tests that only attach `ActivityListener`/`MeterListener` or run without an OTLP collector.
  - *Logging raw payloads, prompts, secrets, or exception messages in spans/metrics:* Violates Rule 14 privacy and secret-hygiene guarantees across every telemetry sink.

### 16. Phase 7 (PR #17): Multi-node HybridCache over PostgreSQL L2 IDistributedCache (Rules 4, 5, 6, 8 & 14)
- **Decision:** Build `src/Kern.Cache` directly on .NET 11's `Microsoft.Extensions.Caching.Hybrid` `11.1.0` (`HybridCache`, MIT license) layered over a pluggable `IKernCacheStore : IDistributedCache` L2 backing store. Default production storage to `PostgresCacheStore` (`kern_cache_entries` table, lock-free `to_regclass` DDL fast-path with advisory lock `739182649`, authoritative database `now()` clock, sliding expiration clamped by `AbsoluteExpiration`, and `KeyPrefix` scoping for counts, pruning, and clears) with `InMemoryCacheStore` for tests and zero-config local development. Register the same singleton instance for both `IKernCacheStore` and `IDistributedCache`, expose `ConfigureHybridCache` as an escape hatch, aggregate startup validation problems in `KernCacheValidator` without echoing raw connection strings or passwords, ship `cache:stats`, `cache:prune`, and `cache:clear --force` CLI commands via `KernCachePackage`, and emit `KernDiagnostics.CacheSource` / `KernDiagnostics.CacheMeter` telemetry tagged only with `kern.cache.operation` and `kern.cache.outcome` (Rule 14).
- **Rejected packages & ideas:**
  - *Mandatory Redis cache server:* Adds an extra infrastructure dependency for local dev and small multi-node clusters; Redis or other external `IDistributedCache` drivers can plug in later without changing application code using `HybridCache`.
  - *Custom serializer, L1 cache, or stampede protection:* Reinvents `Microsoft.Extensions.Caching.Hybrid` (`HybridCache`), violating Rules 5 and 8.
  - *Emitting cache keys or values in traces, metrics, or validation errors:* Cache keys frequently contain tenant IDs, emails, or resource identifiers and values may contain sensitive data, violating Rule 14.

### 17. Phase 7: Multi-node Rate Limiting over ASP.NET Core RateLimiter & PostgreSQL (Rules 4, 5, 8, 9 & 14)
- **Decision:** Build `src/Kern.RateLimiting` directly on ASP.NET Core's built-in `RateLimiter` middleware (`Microsoft.AspNetCore.App`) and `System.Threading.RateLimiting` (`RateLimiter`, `RateLimitLease`, `RateLimitPartition`) with **zero new NuGet packages**. Back distributed fixed-window counters with a pluggable `IRateLimitStore` interface defaulting to `PostgresRateLimitStore` (`kern_rate_limits` table, atomic CTE upsert, lock-free `to_regclass` DDL fast-path with advisory lock `739182650`, and authoritative database `now()` clock), with `InMemoryRateLimitStore` for tests and zero-config local development. Ship `KernRateLimitingPackage`, `KernRateLimitingOptions` (`AddFixedWindow`, `GlobalPolicy`, `ExcludeGlobalPath`, `PostgresConnectionString`), `KernRateLimitPartition` (`ByUserOrIp`, `ByIp`, `ByUser`), `KernRateLimitingValidator`, and `ratelimit:list`, `ratelimit:reset`, `ratelimit:prune` CLI commands. Register `KernRateLimitingPackage` after `KernAuthPackage` so partitioners see `HttpContext.User`. Emit `KernDiagnostics.RateLimitingSource` / `kern.ratelimit.decisions` tagged only with `kern.ratelimit.policy` and `kern.ratelimit.outcome`, and return redacted `429` JSON with `Retry-After`, `"error"`, and `"retryAfterSeconds"` — omitting partition keys and client IPs everywhere (Rule 14).
- **Rejected packages & ideas:**
  - *Custom HTTP middleware bypassing ASP.NET Core `RateLimiter`:* Reinvents endpoint metadata (`.RequireRateLimiting(...)`), policy resolution, global limiters, and rejection handling already built into ASP.NET Core (Rules 5 & 8).
  - *Trusting raw `X-Forwarded-For` headers directly:* Enables trivial client IP spoofing to bypass limits; use ASP.NET Core's explicitly configured Forwarded Headers middleware so partitioners read `HttpContext.Connection.RemoteIpAddress`.
  - *Mandatory Redis rate-limit server:* Adds an extra infrastructure dependency for local dev and small multi-node clusters; Redis or another external store can implement `IRateLimitStore` later without changing application code.
  - *Emitting partition keys or client IPs in telemetry, logs, or `429` responses:* Partition keys often contain user IDs, emails, tenant identifiers, or IP addresses, violating Rule 14 privacy and secret-hygiene guarantees.

### 18. Phase 8: Uniform `KernAIPackage`, shared NuGet packaging metadata, and changelog assembly (Rules 34, 37 & 39)
- **Decision:** Wrap `Kern.AI` in `KernAIPackage : IKernPackage` (`OnAfterRegister` validation, `AddKernAI` service registration, and `ai:agents` / `ai:tools` / `ai:sessions` commands) so all 9 runtime subsystems (`Kern.Data`, `Kern.Observability`, `Kern.Cache`, `Kern.Jobs`, `Kern.Auth`, `Kern.RateLimiting`, `Kern.Realtime`, `Kern.AI`, `Kern.Inertia`) share one uniform `options.Packages.Add(...)` wiring model, and migrate `samples/Kern.Playground/Bootstrap/AppOptions.cs` to use it. Centralize NuGet packaging metadata and the MIT license across projects in `Directory.Build.props`, pack `Kern.Generators` as a Roslyn analyzer (`analyzers/dotnet/cs/Kern.Generators.dll`), and add `scripts/assemble-changelog.sh` to join `changelog.d/` fragments cleanly before release without publishing.
- **Rejected ideas:**
  - *Leaving `Kern.AI` on manual `AddKernAI` / `AddKernAICommands` calls:* Breaks wiring uniformity across runtime subsystems and bypasses `IKernPackage`'s deferred `OnAfterRegister` error aggregation.
  - *Duplicating NuGet package metadata across individual `.csproj` files:* Risks version, license, repository, or author drift across packages.
  - *Packing `Kern.Generators` under `lib/`:* Roslyn incremental source generators must live under `analyzers/dotnet/cs/` so consuming projects load them at compile time rather than as runtime assemblies.
  - *Hand-editing a single shared `CHANGELOG.md` on feature branches:* Causes avoidable merge conflicts and violates Rule 34.

### 19. Phase 8: Release dry-run CI, packed-feed scaffold smoke tests, and upgrade compatibility (Rules 22 & 37–41)
- **Decision:** Keep release preparation runnable on every change without publishing (Rules 37 & 39) by pairing a dry-run packing and changelog-assembly CI workflow with packed-feed `kern new` scaffold smoke tests (verifying the generated projects and guides work end-to-end against locally packed `Kern.*` packages rather than source project references, per Rules 22 & 41). Start the initial release at `0.0.1` and default `scripts/next-version.sh` and `.github/workflows/release.yml` to `patch` bumps unless the maintainer selects `minor`, `major`, or an explicit SemVer override (Rule 38). Document zero-downtime multi-node upgrade steps in `docs/kern/upgrading.md` without referencing any coming version number (Rules 38 & 40), and enforce data-preserving upgrade compatibility across EF Core migrations and every PostgreSQL subsystem store (`Kern.Jobs`, `Kern.Jobs.Workflows`, `Kern.Auth`, `Kern.Cache`, `Kern.RateLimiting`) via `UpgradeCompatibilityTests`.
- **Rejected ideas:**
  - *Auto-publishing packages or tags on merge:* Violates Rule 37; publishing requires explicit maintainer approval.
  - *Testing `kern new` scaffolds only against in-repo `ProjectReference` links:* Misses missing pack assets, analyzer layout errors (`analyzers/dotnet/cs/`), and version-resolution bugs that consumers hit when installing from a NuGet feed (Rule 41).
  - *Hardcoding upcoming version numbers in docs or upgrade guides:* Goes stale before release and violates Rule 38.
  - *Dropping or recreating subsystem tables during upgrades:* Breaks rolling deploys, invalidates active auth cookies (`kern_data_protection_keys`), and risks losing queued jobs, workflow state, sessions, or rate-limit counters (Rules 9 & 40).

### 20. Verification Framework (`Kern.Verify`) & Endpoint Auth/Role Matrix
- **Decision:** Build `src/Kern.Verify` as an `IKernPackage` (`KernVerifyPackage`) directly on `Kern.Core`, `Microsoft.AspNetCore.TestHost` `11.0.1` (MIT), and `Spectre.Console`. Support built-in framework verifiers (health, routes, auth registration, Inertia protocol, and fail-closed `framework:auth-matrix`), strongly-typed C# feature verifiers (`IKernVerifier`), and deterministic CLI/JSON reporting (`verify [--feature] [--category] [--url] [--list] [--json]`). Mint persona sessions in-process via ASP.NET Core's real `IAuthenticationService.SignInAsync` (exercising `Kern.Auth` ticket stores and Data Protection with zero hard dependency on `Kern.Auth`) or via a pluggable `AuthenticateRequestAsync` callback.
- **Rejected ideas:**
  - *Hard-coding cookie/session internals inside `Kern.Verify`:* Couples verification to one auth provider; calling `SignInAsync` through `IAuthenticationService` tests the real auth stack and remains provider-agnostic (Rules 5 & 8).
  - *Opt-in per-route auth checks without complete route coverage:* Leaves newly added endpoints silently unprotected; `RequireCompleteCoverage = true` by default fails loudly on any unclassified route (Rule 11).

### 21. Cluster-Wide Recurring Cron Scheduler in `Kern.Jobs` (Rules 5, 6, 9, 13 & 14)
- **Decision:** Add a declarative, multi-node safe recurring cron scheduler inside `src/Kern.Jobs/Scheduling/` (`KernJobsOptions.Schedule<TJob>(...)`, `IKernScheduler`, `KernScheduler`, `KernSchedulerHostedService`, `IScheduleStore`, `PostgresScheduleStore`, and `InMemoryScheduleStore`). Use `Cronos` `0.13.0` (MIT license, released April 2026, zero external dependencies) for 5-field cron parsing and DST-aware IANA time zone calculations (Rule 5 & Rule 6). Persist schedule watermarks in `kern_schedules` with a lock-free `to_regclass` DDL fast-path + transaction-scoped advisory lock (`739182651`), authoritative PostgreSQL `now()` clock, atomic `FOR UPDATE SKIP LOCKED` due-slot claims, and deterministic per-slot queue deduplication keys (`kern:schedule:<name>:<unixSeconds>`) so every cron slot enqueues at most once across any number of web/worker nodes. Ship `schedule:list` and `schedule:run <name>` CLI commands, aggregate startup validation in `KernJobsValidator`, and emit redacted `KernDiagnostics.JobsSource` / `kern.schedules.triggered` telemetry (no job payloads or secrets).
- **Rejected ideas:**
  - *Writing a custom cron + DST timezone parser:* Reinvents a subtle date/DST problem already solved cleanly by `Cronos` (Rule 5).
  - *Running cron timers in-process without shared watermarks:* Causes duplicate job execution on every node in a multi-node cluster (violates Rule 9).
  - *Enqueuing backlogged missed slots after downtime:* Risks thundering-herd job storms on recovery; advancing `next_run_at` to the next future occurrence after authoritative `now()` keeps recovery predictable.

### 22. Transactional Email (`Kern.Mail`) on `Kern.Jobs`, Blazor SSR `HtmlRenderer`, and `MailKit` (Rules 5, 6, 8, 14 & 19)
- **Decision:** Build `src/Kern.Mail` (`KernMailPackage`, `IKernMailer`, `IMailTransport`, `SendMailJob`, `RazorMailTemplateRenderer`, `SmtpMailTransport`, `HttpApiMailTransport`, `InMemoryMailTransport`, `KernMailValidator`, and `mail:info` / `mail:test` commands) directly on `Kern.Jobs` (default queued dispatch for multi-node reliability and retries), ASP.NET Core's built-in Blazor SSR `HtmlRenderer` (with automatic plain-text fallback), `IHttpClientFactory` (Resend/Postmark/Generic HTTP APIs), and `MailKit` `5.2.1` (MIT license, .NET Foundation, 320M+ downloads, actively released). Enforce strict RFC 5322 address parsing, CRLF header-injection rejection, reserved-header protection, and Rule 14 redaction across logs, traces (`KernDiagnostics.MailSource`), metrics (`KernDiagnostics.MailMeter`), validation errors, and CLI output.
- **Rejected packages & ideas:**
  - *`System.Net.Mail.SmtpClient`:* Officially marked obsolete/not recommended by Microsoft for new development in favor of `MailKit`.
  - *Custom template engine or `FluentEmail` wrapper:* Duplicates ASP.NET Core's built-in Blazor SSR `HtmlRenderer` and wraps transport APIs unnecessarily (Rules 5 & 8).
  - *Synchronous HTTP-request-blocking sends by default:* Blocks web threads on SMTP/API latency and loses mail on transient failures; default `SendAsync` / `SendTemplateAsync` dispatches via `Kern.Jobs`, with `SendNowAsync` available for explicit direct sends and `mail:test`.
  - *Logging recipient addresses, subjects, bodies, reset links, or SMTP/API credentials:* Violates Rule 14 PII and secret hygiene across logs, telemetry, error messages, and CLI output.

### 23. External OAuth/OIDC Login & Multi-Node Personal Access / API Tokens (Rules 5, 6, 8, 9, 13 & 14)
- **Decision:** Expand `Kern.Auth` using ASP.NET Core's built-in `Microsoft.AspNetCore.Authentication.OAuth` (`Microsoft.AspNetCore.App`) and official `Microsoft.AspNetCore.Authentication.OpenIdConnect` `11.0.1` (MIT license, released with .NET 11) with full startup validation (`KernAuthValidator`), open-redirect sanitization (`KernRedirectValidator`), and fresh `"kern:sid"` stamping in `OnTicketReceived` to prevent session fixation. For multi-node Personal Access / API Tokens, store only `SHA-256(token)` hashes in `kern_api_tokens` behind `IApiTokenStore` (`PostgresApiTokenStore` with a read-only `SELECT` fast-path and 60-second throttled `last_used_at` `UPDATE`s against authoritative DB `now()` + `InMemoryApiTokenStore` fake), expose `IKernApiTokenManager`, authenticate `Authorization: Bearer` headers through `KernApiTokenAuthenticationHandler` routed via ASP.NET Core's `AddPolicyScheme` (`Kern.Smart`), enforce scopes via `RequireScope` / `RequireApiTokenScope`, redact tokens from all logs/traces/responses, and ship `auth:tokens` and `auth:token-revoke` CLI commands.
- **Rejected packages & ideas:**
  - *Custom OAuth/OIDC protocol handler:* Reinvents ASP.NET Core's battle-tested `OAuthHandler` and `OpenIdConnectHandler` (Rules 5 & 8).
  - *Stateless self-contained JWTs for Personal Access Tokens:* Cannot be immediately revoked across all nodes without a shared revocation store and risk leaking claims in bearer payloads; opaque high-entropy `kern_pat_` tokens stored as SHA-256 hashes in PostgreSQL provide immediate cross-node revocation and `last_used_at` tracking (Rules 9, 13 & 14).
  - *Storing plaintext API tokens or echoing tokens in errors/telemetry:* Violates Rule 14; plaintext tokens are returned once at creation time and never persisted or logged.

### 24. Multi-node Object & File Storage (`Kern.Storage`) over `AWSSDK.S3` (Rules 5, 6, 8, 9, 11, 14 & 19)
- **Decision:** Build `src/Kern.Storage` around `IKernStorage` with streaming `PutAsync`/`GetAsync`/`DeleteAsync`/`ExistsAsync`/`GetMetadataAsync`, time-limited signed download/upload URLs (`CreateSignedDownloadUrlAsync`/`CreateSignedUploadUrlAsync`), and `CheckHealthAsync`. Ship three drivers behind `IKernStorage`: `S3Storage` on `AWSSDK.S3` `4.1.100.3` (Apache-2.0, actively released, supporting AWS S3, Cloudflare R2, MinIO, and DigitalOcean Spaces), `LocalFileStorage` strictly for zero-config local dev with canonical path-traversal guards, symlink escape checks, and atomic writes, and `InMemoryStorage` for deterministic tests. Enforce strict defaults in `KernStorageValidator` (rejecting path traversal, control/null characters, disallowed content types, oversized streams, and invalid signed URL lifetimes) and aggregate startup errors in `KernStoragePackage.OnAfterRegister`. Emit redacted `KernDiagnostics.StorageSource` / `StorageMeter` telemetry and redact credentials/signed URL query tokens in `StorageSignedUrl.ToString()`, `KernStorageHealthCheck`, `storage:info`, and `storage:check`.
- **Rejected packages & ideas:**
  - *Storing user uploads on node-local disk in production:* Breaks multi-node horizontal scaling (Rule 9); `LocalFileStorage` is scoped strictly to zero-config local development.
  - *Custom S3 SigV4 HTTP client:* Reinvents signing, retry, and S3-compatible endpoint handling already battle-tested in `AWSSDK.S3` (Rules 5 & 8).
  - *Allowing arbitrary MIME types (such as `text/html` or `image/svg+xml`) by default:* Enables stored XSS when downloads are served inline; `AllowedContentTypes` ships with a safe non-executable default allowlist that apps can extend explicitly.

### 25. Optional Redis Backplane Drivers (`Kern.Redis`) over `StackExchange.Redis` (Rules 5, 6, 8, 9, 10, 11, 14 & 19)
- **Decision:** Add `src/Kern.Redis` (`KernRedisPackage`, `KernRedisOptions`, `KernRedisValidator`, `KernRedisHealthCheck`, `RedisRealtimeBackplane`, `RedisCacheStore`, `RedisRateLimitStore`, `RedisAuthSessionStore`) built directly on `StackExchange.Redis` `3.6.0` (MIT license, actively released in 2026, widely adopted, `net10.0`-compatible with `net11.0`). PostgreSQL remains the zero-extra-infrastructure default; `KernRedisPackage` replaces any enabled subset of `IRealtimeBackplane`, `IKernCacheStore`/`IDistributedCache`, `IRateLimitStore`, and `IAuthSessionStore` inside `OnAfterRegister` so package registration order does not matter. Use Redis server `TIME` inside atomic Lua scripts for production expirations and fixed windows, Cluster-safe hash tags (`{prefix:cache}`, `{prefix:rl}`, `{prefix:auth}`), native `PEXPIREAT` TTLs, SHA-256 hashed Redis keyspace identifiers for partition keys and user IDs, native synchronous `IDatabase.ScriptEvaluate` for sync `IDistributedCache` calls, and redacted errors/health checks/telemetry reusing `KernDiagnostics` (Rule 14). Validate all four Redis drivers against the exact same shared contract test suites as PostgreSQL and InMemory (Rule 19).
- **Rejected ideas:**
  - *Making Redis mandatory for multi-node deployments:* Violates Kern's zero-extra-infrastructure PostgreSQL default for local dev and smaller clusters.
  - *Using `.GetAwaiter().GetResult()` inside sync `IDistributedCache` methods:* Violates async/deadlock safety (`BannedSymbols.txt`); `StackExchange.Redis` exposes native synchronous `IDatabase` methods.
  - *Using `KEYS` or `SCAN` for cache clearing, pruning, or partition resets:* Poor performance and unsafe on large shared Redis instances; dedicated ZSET/SET indexes handle scoping and cleanup in deterministic batches.

### 26. Rule 16 Shared UI Primitives (`Kern.Core.UI`) & Fail-Closed Ops Dashboard (`Kern.Admin`) (Rules 5, 9, 10, 11, 14 & 16)
- **Decision:** Settle shared UI conventions in `Kern.Core` (`KernUiConventions`, `KernUiTokens`, `KernUiContext`, `IKernUiContextAccessor`, `KernConflictProblem`, `KernUiPackage`, and embedded `/vendor/kern-ui/kern-ui.css`) with zero new NuGet packages. Keep `KernUiPackage` / `AddKernUi()` opt-in via idempotent `KernUiBuilder` so default `KernApp` incurs zero `IHttpContextAccessor` AsyncLocal overhead on plain requests. Ship `src/Kern.Admin` (`Microsoft.NET.Sdk.Razor`) with zero-JS Blazor SSR pages (`RazorComponentResult`), embedded `/vendor/kern-admin/kern-admin.css` overridable via `CompositeFileProvider`, fail-closed `AuthorizationPolicy` (null by default, validated in `OnAfterRegister`), scoped `KernAdminAuthorizationResultHandler` (leaving non-admin endpoints untouched), explicit `IAntiforgery.ValidateRequestAsync` CSRF validation and unknown-field rejection on safe POST actions, strict Rule 14 redaction/allowlist projections (never exposing payloads, session keys/hashes, API tokens, cache keys/values, or rate-limit partition keys/IPs), and an instance-scoped `IKernVerifyReportStore` in `Kern.Verify`.
- **Rejected ideas:**
  - *Auto-registering `AddHttpContextAccessor()` globally in `KernApp`:* Adds AsyncLocal overhead to every HTTP request even for pure JSON APIs that never render UI.
  - *Mounting `/_kern/admin` openly in Development or defaulting to an implicit policy:* Violates Rules 11 & 14; operators must explicitly configure `AuthorizationPolicy`.
  - *Showing raw job payloads, workflow step outputs/tokens, cache keys, or rate-limit partition keys in admin views:* Violates Rule 14 secret and PII hygiene.

### 27. Multi-node Distributed Locks (`IKernLock`) with Fencing Tokens (Rules 5, 9, 11, 13, 14 & 19)
- **Decision:** Add distributed lock abstractions (`IKernLock`, `IKernLockLease`, `ILockStore`), validation/SHA-256 hashing (`KernLockValidation`), `InMemoryLockStore`, `KernLockManager`, and CLI commands (`lock:list`, `lock:release --force`) inside `src/Kern.Core/Locks/`; add the PostgreSQL driver and package (`PostgresLockStore`, `PostgresLockSchema` with advisory lock `739182653`, `KernLocksPackage`, `KernLocksOptions`, `KernLocksValidator`, `AddKernLocks`) inside `src/Kern.Data/Locks/`; and add `RedisLockStore` (atomic Lua scripts over Redis server `TIME`, persistent `INCR` fencing counters with no TTL, Cluster-safe `{prefix:lock}` hash tag, `KernRedisOptions.UseLocks = true`) inside `src/Kern.Redis/Drivers/`. Reuse existing packages with zero new NuGet dependencies and zero new packable projects. Enforce strict fencing-token monotonicity across releases, force-releases, and expiries by retaining expired `kern_locks` rows (`expires_at = to_timestamp(0)`) and never expiring Redis fence counter keys. Hash lock names with SHA-256 in telemetry (`KernDiagnostics.LocksSource` / `kern.lock.operations` tag `kern.lock.name_hash`), `LockSummary`, contention errors, CLI output, and Redis keyspace/values (Rule 14).
- **Rejected ideas:**
  - *Adding a separate `Kern.Locks` packable NuGet package:* Adds packaging and project-reference overhead for a small correctness primitive that fits naturally across existing `Kern.Core`, `Kern.Data`, and `Kern.Redis` packages.
  - *Deleting lock rows on release:* Resets `fencing_token` back to `1` on the next acquisition, breaking strict monotonicity required to fence stale lease holders across nodes.
  - *Using `SemaphoreSlim` or node-local timers for cluster-wide mutual exclusion:* Violates Rule 9 multi-node safety.
  - *Emitting raw lock names in traces, metrics, CLI output, or Redis keys:* Lock names often carry tenant, account, or job identifiers (Rule 14).

### 28. Test-Runner-Agnostic `Kern.Testing` Harness (Rules 5, 6, 8, 9, 14, 19 & 21)
- **Decision:** Add `src/Kern.Testing` (`KernTestApp<TEntryPoint>`, `KernTestAppOptions`, `KernAssertionException`, `KernMailAssertions`, `KernJobAssertions`, `KernStorageAssertions`, `KernRealtimeAssertions`, `InertiaTestExtensions`) using **zero new NuGet packages** — reusing already-approved `Microsoft.AspNetCore.Mvc.Testing` `11.0.1` and `Microsoft.Extensions.TimeProvider.Testing` `11.1.0` alongside `KernPostgresTestDatabase` (`Kern.Data`). Keep every `KernTestApp<TEntryPoint>` instance completely isolated (own `FakeTimeProvider`, own in-memory fakes/recorders, own optional PostgreSQL database, zero global/static mutable state), mint sessions through ASP.NET Core's real `IAuthenticationService.SignInAsync`, wrap real subsystem drivers (`InMemoryQueueDriver`, `InMemoryRealtimeBackplane`, `InMemoryMailTransport`) without modifying production drivers, and redact cookies, tokens, mail bodies, job payloads, and realtime payloads from assertion error messages (Rule 14).
- **Rejected ideas:**
  - *Static Laravel-style facades (`Mail.AssertSent(...)`, `Queue.Fake()`):* Introduces global mutable state that breaks parallel tests and violates Rule 9.
  - *Taking a dependency on xUnit/NUnit/MSTest inside `Kern.Testing`:* Ties consuming apps to one test runner; throwing `KernAssertionException` keeps `Kern.Testing` runner-agnostic.
  - *Mutating process environment variables (`DATABASE_URL`) in `UsePostgres(...)`:* Breaks concurrent isolated test apps and violates Rule 9; `KernTestApp` passes connection strings through per-host `IConfiguration` and optional `configureServices`.

### 29. Multi-Node Transactional Outbox (`Kern.Data.Outbox`) (Rules 3, 4, 9, 10, 14 & 20)
- **Decision:** Place the core transactional outbox (`IKernOutbox`, `IOutboxStore`, `IOutboxHandler`, `PostgresOutboxStore`, `InMemoryOutboxStore`, `KernOutboxRelayService`, `KernOutboxPackage`, `outbox:status`, `outbox:relay`) inside `Kern.Data/Outbox/` rather than creating a new packable project, and place subsystem adapters (`JobOutboxHandler`, `MailOutboxHandler`, `RealtimeOutboxHandler`) in `Kern.Jobs`, `Kern.Mail`, and `Kern.Realtime` (all registered via `TryAddEnumerable`). Persist rows in `kern_outbox_messages` (lock-free `to_regclass` fast-path + advisory lock `739182652`), claim batches with `FOR UPDATE SKIP LOCKED` + `lease_token` fencing on PostgreSQL `now()`, enforce idempotency with `ux_kern_outbox_dedup` (`WHERE dedup_key IS NOT NULL`), and keep `Kern.Jobs` direct-enlistment available via `PostgresQueueDriver.PushAsync(item, DbTransaction?, ct)`. Relay `mail` and `realtime` through `IKernMailer` / `SendMailJob` and `IKernBroadcaster` so external drivers (such as `Kern.Redis`, SMTP, and HTTP mail APIs) receive at-least-once post-commit delivery with derived `outbox:{id}` deduplication keys. Zero new NuGet packages.
- **Rejected ideas:**
  - *Adding a separate `Kern.Outbox` NuGet package:* Would introduce unnecessary package-count drift and circular dependency pressure with `Kern.Jobs`, `Kern.Mail`, and `Kern.Realtime`, which already depend on `Kern.Data`.
  - *Storing exception messages or raw payloads in relay telemetry/logs/CLI:* Violates Rule 14; relay spans/metrics emit only `kern.outbox.kind` and `kern.outbox.outcome`, and `FailAsync` records only the exception type name during relay.
  - *Two-phase commit (2PC / XA) across PostgreSQL, Redis, and SMTP:* Adds fragile cross-system coordination unsupported by HTTP/SMTP mail providers and Redis pub/sub; the PostgreSQL outbox + at-least-once fenced relay is simpler and resilient to node crashes.

### 30. Unique Jobs, `IKernLock` Overlap Prevention, Durable Chains/Batches & Failed-Job Pruning (`Kern.Jobs`) (Rules 5, 9, 11, 13, 14, 19 & 20)
- **Decision:** Extend `Kern.Jobs` with zero new NuGet packages:
  1. **Unique jobs:** Build job-level `Unique`, `UniqueBy<TJob>(selector, onConflict)`, and `KernUniqueBehavior` (`Reject` / `Merge`) directly on `ux_kern_jobs_dedup` (`DeduplicationKey`) plus `IQueueDriver.FindByDeduplicationKeyAsync` for `Merge` lookups returning existing active job IDs. Hash derived unique keys with SHA-256 (`kern:uniq:<sha256>`) and validate key length/control characters at both `KernQueue` and driver boundaries (Rules 14 & 20).
  2. **Overlap prevention / per-job concurrency limits:** Reuse `IKernLock` (`Kern.Core.Locks` / `Kern.Data.Locks` / `Kern.Redis`) via shared `KernJobOverlapLock` (`WithoutOverlapping`, `OverlapBy<TJob>`, `MaxConcurrent`, `OverlapLockTtl`, `OverlapReleaseDelay`). Hash lock keys with SHA-256 in telemetry, renew acquired lock leases on the worker heartbeat loop, and release contended jobs via `ReleaseAsync(..., preserveAttempt: true)` so contention never burns `MaxAttempts`. Fail loudly if `IKernLock` is not registered (no silent single-node fallback — Rule 9 & 11).
  3. **Durable chains and batches:** Add `IJobBatchStore` (`PostgresJobBatchStore` with `kern_job_batches` / `kern_job_batch_items`, lock-free `to_regclass` fast-path + advisory lock `739182654`, `FOR UPDATE` row locking, and `InMemoryJobBatchStore` fake) plus `IKernJobBatches` / `JobBatchBuilder` and internal envelope job `kern.batch.item` (`BatchEnvelopeJob`). Envelope dispatch keeps `kern_jobs` schema untouched for zero-downtime rolling upgrades, supports sequential chains and parallel batches with durable `Then` / `Catch` / `Finally` callbacks, deduplicates callback/item enqueues deterministically, tracks progress without exposing payloads, and adds `queue:batch [<id>] [--limit N]`.
  4. **Failed-job CLI & redaction:** Add `IQueueDriver.ForgetFailedAsync(long? failedJobId, ct)` and `queue:forget <id|--all>`, accept `--all` (alongside `all`) on `queue:retry`, and redact exception messages in `queue:failed`, worker persistence, and batch item failures via `KernJobRedactor`.
- **Rejected ideas:**
  - *Adding columns to `kern_jobs` for batch/chain metadata:* Would require `ALTER TABLE kern_jobs` during upgrades and duplicate batch state across queued rows; `BatchEnvelopeJob` keeps `kern_jobs` additive-free and carries only `{ batchId, sequence }`.
  - *Falling back silently to an in-process `SemaphoreSlim` or `InMemoryLockStore` when `IKernLock` is missing:* Violates Rule 9 multi-node safety and Rule 11 explicit failure semantics.
  - *Storing raw `UniqueBy` / `OverlapBy` selector strings in DB dedup keys or telemetry:* Selectors frequently carry emails, account IDs, or tenant keys; SHA-256 hashing prevents PII leakage (Rule 14).

### 31. HTTP `Idempotency-Key` Support for Unsafe Methods (Rules 5, 9, 10, 11, 13, 14 & 19)
- **Decision:** Add HTTP idempotency abstractions (`IIdempotencyStore`, `IdempotencyRecord`, `IdempotencyClaimResult`, `KernIdempotencyOptions`, `KernIdempotencyValidation`, `KernIdempotencyValidator`, `InMemoryIdempotencyStore`, `KernIdempotencyEndpointFilter`, `.RequireIdempotency(...)`, `TeeCaptureStream`, and `idempotency:prune`) inside `src/Kern.Core/Idempotency/`; add the PostgreSQL driver and package (`PostgresIdempotencyStore`, `PostgresIdempotencySchema` with advisory lock `739182655`, `KernIdempotencyDataValidator`, `KernIdempotencyExtensions`, `KernIdempotencyPackage`) inside `src/Kern.Data/Idempotency/`; and add `RedisIdempotencyStore` (atomic Lua scripts over Redis server `TIME`, Cluster-safe `{prefix:idem}` hash tag, `KernRedisOptions.UseIdempotency = true`) inside `src/Kern.Redis/Drivers/`. Reuse existing packages with zero new NuGet dependencies and zero new packable projects. Partition entries by length-prefixed SHA-256 `(key, partition, method, path)` scope hashes, fingerprint requests with SHA-256 `(method, path, queryString, normalizedContentType, bodyHash)`, fence completion/release with `owner_token`, default `.RequireIdempotency()` to `required: false` (supporting `required: true` explicitly), enforce strict key validation and bounded request/response streaming, strip all sensitive headers (`Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`, etc.) via a fail-closed allowlist plus explicit denylist, and emit redacted `KernDiagnostics.IdempotencySource` / `kern.idempotency.requests` telemetry.
- **Rejected ideas:**
  - *Adding a separate `Kern.Idempotency` packable NuGet package:* Adds unnecessary packaging overhead for a compact cross-cutting primitive that mirrors `Kern.Core.Locks` / `Kern.Data.Locks` / `Kern.Redis`.
  - *Single-statement CTE `INSERT ... ON CONFLICT` + `SELECT` for PostgreSQL claims:* Under `READ COMMITTED`, a concurrent loser can miss a newly committed row in the same snapshot; using a two-statement claim/select loop with bounded retry is race-free.
  - *Allowlisting all response headers or relying only on a denylist:* Risks leaking custom secret/session headers on replay; combining an explicit safe allowlist with a hard forbidden-header denylist enforces Rule 14 fail-closed.
  - *Buffering unbounded response bodies in memory before caching:* Exposes nodes to memory exhaustion; `TeeCaptureStream` streams directly to the client and drops its capture buffer on overflow while releasing the in-flight claim.

### 32. Pagination & Query Helpers (`Kern.Core.Pagination`, `Kern.Data.Pagination`, `Kern.Generators`) (Rules 5, 8, 9, 11, 14 & 16)
- **Decision:** Keep pagination models (`Paginated<T>`, `CursorPage<T>`, `SortDirection`), strict query-string parsing (`PaginationQueryParser` rejecting unknown, duplicate, conflicting, negative, non-integer, and oversized parameters with HTTP 400 `ValidationProblemDetails`), tamper-evident encrypted cursor encoding (`IKernCursorCodec` / `DataProtectionCursorCodec` backed by ASP.NET Core `IDataProtectionProvider` with chained purpose strings and registered via opt-in `AddKernPagination()`), in-memory parity helpers (`KernEnumerablePaginationExtensions`), and the pure C# zero-JS Blazor SSR `KernPager` component (using Rule 16 `/vendor/kern-ui/kern-ui.css` tokens) inside `src/Kern.Core/Pagination/` while keeping `Kern.Core.csproj` on `Microsoft.NET.Sdk`. Add EF Core `PaginateAsync` and parameterized keyset `CursorPaginateAsync` extensions directly over `IQueryable<T>` in `src/Kern.Data/Pagination/`. Teach `Kern.Generators` to emit reusable generic `Paginated<T>` and `CursorPage<T>` TypeScript interfaces while preserving `KERN001` diagnostics for unsupported inner types. Zero new NuGet or npm packages.
- **Rejected ideas:**
  - *Switching `Kern.Core.csproj` to `Microsoft.NET.Sdk.Razor`:* Unnecessary SDK change for a single lightweight `ComponentBase` pager; pure C# `BuildRenderTree` with literal sequence numbers keeps `Kern.Core` minimal.
  - *Returning raw unencrypted IDs/sort keys as Base64 cursors:* Leaks database key ordering/values and permits tampering or cross-endpoint replay (Rule 14); Data Protection encrypts, authenticates, and chains per-endpoint purpose strings across multi-node clusters.
  - *Wrapping EF Core in a custom query builder or repository base class:* Duplicates EF Core's `IQueryable<T>` and violates Rules 5 & 8.
  - *Silently clamping negative pages, oversized `perPage`, or ignoring unknown sort/query parameters:* Violates Rule 11; bad inputs return explicit HTTP 400 `ValidationProblemDetails`.

### 33. Resource Authorization Policies, `Inertia.Can`, `[KernCan]`, & Resource Auth Matrix (Rules 5, 8, 9, 10, 11, 14 & 20)
- **Decision:** Build resource authorization directly on ASP.NET Core `IAuthorizationService`, `AuthorizationHandler<TRequirement, TResource>`, and `AuthorizationOptions` with zero new NuGet or npm packages and zero new packable projects.
  1. **Core helpers & startup validation (`Kern.Core.Authorization`):** Add `KernResourcePolicyExtensions` (`AddKernResourcePolicy<TResource>` with `DelegateResourceAuthorizationHandler<TResource>` keyed by `KernResourceRequirement(policyName)` and `AddKernResourcePolicy<TRequirement, THandler>` registering scoped handlers), `KernAuthorizationValidation`, `KernAuthorizationOptions.RequirePolicies(...)`, and `KernAuthorizationStartupValidator` invoked in `KernApp.BuildFromPrepared` after route mapping. Collect and report every invalid or unregistered policy name across endpoint metadata and `RequiredPolicies` in a single `KernStartupException` (while respecting custom `IAuthorizationPolicyProvider` implementations).
  2. **Inertia `can` helper & strict TS output (`Kern.Inertia`, `Kern.Generators`):** Add `Inertia.Can(...)` overloads evaluating `IAuthorizationService` into boolean flags or redacted `{ actionKey: boolean }` maps (never leaking policy names, failing closed on `null` resource factories, and rejecting blank/duplicate/oversized/control-char inputs). Add `[KernCan(...)]` so `Kern.Generators` emits closed strict TypeScript object types (`{ readonly edit: boolean; readonly delete: boolean; }`) with zero `any` and reports `KERN002` on invalid declarations.
  3. **Resource Auth Matrix (`Kern.Verify`):** Add `ResourceAuthMatrixRule`, `KernAuthMatrixOptions.AddResourcePolicy(...)`, and `ResourceAuthMatrixEvaluator` to verify explicit `persona × resource × action` expectations inside isolated DI scopes per cell, failing closed on missing persona expectations, `null` resources, unknown personas, or unexpected allow/deny results.
  4. **Playground reference (`samples/Kern.Playground`):** Add `TaskPolicies` / `TaskItemAuthorizationHandler` (owner-only edit/delete with `Admin` override; unowned tasks editable/deletable only by `Admin`), additive nullable `OwnerId` migration (`[JsonIgnore]` on `TaskItem` so internal user IDs never leak), `PATCH` and `DELETE /api/tasks/{id:int}` authorization checks, `Inertia.Can` + per-task `taskCan` props rendered in `TaskTable.tsx`, and Auth Matrix coverage across `anonymous`, `member`, `other-member`, and `admin`.
- **Rejected ideas:**
  - *Custom policy/RBAC engine or renaming `IAuthorizationService`:* Duplicates ASP.NET Core's authorization pipeline and violates Rules 5 & 8.
  - *Exposing `OwnerId` or policy names in API/Inertia/403 payloads:* Leaks internal user identifiers and authorization structure (Rule 14).
  - *Allowing open `Record<string, boolean>` as the only TS representation for `Inertia.Can` maps:* Loses compile-time typo protection under `noUncheckedIndexedAccess`; `[KernCan(...)]` emits exact closed object types while keeping `IReadOnlyDictionary<string, bool>` supported.
  - *Defaulting missing Auth Matrix persona expectations to `false` or skipping them:* Weakens fail-closed verification (Rule 11); every persona must declare an explicit expectation.

### 35. End-to-End File Uploads for Inertia and Blazor SSR (`Kern.Storage.Uploads`) (Rules 5, 9, 11, 13, 14, 16 & 19)
- **Decision:** Add typed upload binding, strict magic-byte/extension/MIME validation, direct presign+confirm coordination, and durable orphan cleanup inside `src/Kern.Storage/Uploads/` with **zero new NuGet or npm packages** and **zero new packable projects** (referencing `Kern.Data` and `Kern.Jobs` from `Kern.Storage`, matching `Kern.Auth`, `Kern.Mail`, and `Kern.AI`). Reuse `KernStorageValidator` for size, content type, and path safety; reject unknown multipart form/file fields explicitly (while allowing ASP.NET Core's `__RequestVerificationToken` field for Blazor SSR CSRF forms); reject traversal filenames (`../`, `/`, `\`, null bytes, control chars) rather than silently stripping segments; cross-check extensions against MIME types (disallowing `application/octet-stream` spoofing of mapped extensions); and inspect up to 64 leading bytes (`UploadMagicBytes`) for PNG, JPEG, GIF, WebP, PDF, JSON (including full `true`/`false`/`null` literal matching), plain text, and CSV. Persist direct presigned uploads behind `IPendingUploadStore` (`PostgresPendingUploadStore` with `kern_pending_uploads`, lock-free `to_regclass` fast-path, advisory lock `739182657`, authoritative database `now()` clock, and `FOR UPDATE SKIP LOCKED` orphan claiming; plus `InMemoryPendingUploadStore` fake for tests/dev). Expose explicit `RegisterOrphanUploadCleanup` / `ScheduleOrphanUploadCleanup` extensions on `KernJobsOptions` so standalone `KernStoragePackage` apps do not require `KernJobsPackage` while monoliths schedule sweeps in one line. Verify direct uploads on confirm (existence, owner match, declared size, Content-Type, magic bytes), deleting rejected mismatches safely, and redact signed URLs/tokens in `PresignUploadResult.ToString()`, errors, and telemetry (Rule 14).
- **Rejected ideas:**
  - *Adding a third-party MIME-sniffing NuGet package:* Overkill for checking leading signatures of common upload formats; a 64-byte `ReadOnlySpan<byte>` matcher adds zero dependencies and zero heap allocations on hot paths (Rule 5).
  - *Silently stripping directory prefixes from traversal filenames (`Path.GetFileName`):* Violates Rule 11 by masking malicious or malformed client paths instead of rejecting them loudly.
  - *Trusting client-declared Content-Type or size alone on direct presigned uploads:* Allows attackers to upload mismatched sizes, disallowed MIME types, or executable payloads directly to object storage; the confirm endpoint verifies actual object metadata and leading magic bytes and deletes rejected objects.
  - *Storing pending uploads in process memory across web nodes:* Breaks multi-node confirm and orphan cleanup (Rule 9); PostgreSQL `kern_pending_uploads` with `FOR UPDATE SKIP LOCKED` coordinates nodes without sticky sessions.

### npm (`samples/Kern.Playground/package.json`)

| Package | Version | License | Purpose |
| --- | --- | --- | --- |
| `@inertiajs/react` | `3.12.0` | MIT | Inertia v3 React adapter |
| `@microsoft/signalr` | `11.0.0` | MIT | SignalR client for `.Live(...)` Inertia prop invalidation |
| `react` / `react-dom` | `19.3.1` | MIT | UI runtime for Inertia pages |
| `@types/react` / `@types/react-dom` | `19.3.4` / `19.3.0` | MIT | React type definitions |
| `vite` | `8.4.6` | MIT | Asset bundler and HMR dev server |
| `@vitejs/plugin-react` | `6.4.0` | MIT | React Refresh and JSX transform |
| `typescript` | `7.1.2` | Apache-2.0 | Strict static type checking |
| `tailwindcss` / `@tailwindcss/vite` | `4.3.5` | MIT | Utility CSS framework and Vite plugin |
| `@biomejs/biome` | `2.6.12` | MIT / Apache-2.0 | Strict JS/TS/CSS linter and formatter |

## Deferred & Rejected Roadmap Ideas (Rule 36)

Explicitly record roadmap ideas we are **not** implementing yet so they are not re-proposed without new information. Reopen an entry only when its stated condition is met.

### Multi-tenancy
- **Decision:** Defer.
- **Reason:** Multi-tenancy has a large cross-cutting scope affecting authentication (`Kern.Auth`), data scoping (`Kern.Data`), queues/workflows/schedules (`Kern.Jobs`), caches (`Kern.Cache`), rate limits (`Kern.RateLimiting`), object storage (`Kern.Storage`), realtime channels (`Kern.Realtime`), and ops screens (`Kern.Admin`). Adding tenant settings and isolation hooks speculatively would complicate configuration, defaults, and security boundaries before concrete uses exist (Rules 3 & 14).
- **Condition to reopen:** Two real Kern applications require tenant isolation with distinct needs, backed by an agreed written design covering data scoping, cross-node background work, cache/rate-limit/storage isolation, realtime authorization, and admin redaction.

### Vue / Svelte Inertia adapters and Inertia SSR
- **Decision:** Defer.
- **Reason:** Kern supports React 19 via `@inertiajs/react` (with strict TypeScript `.d.ts` generation in `Kern.Generators`) alongside zero-Node native Blazor SSR (`RazorComponentResult<TComponent>`). Keeping Inertia React-only avoids splitting maintenance, testing, CLI scaffolding (`Kern.Cli`), verification checks (`Kern.Verify`), and documentation across multiple frontend adapters and an additional SSR runtime before they are requested.
- **Condition to reopen:** An explicit request or maintainer decision to support Vue, Svelte, or Inertia SSR, paired with a plan covering adapter packages, `Kern.Cli` templates, `Kern.Generators` type emission, `Kern.Verify` checks, and `samples/Kern.Playground` coverage.

### Second database engine
- **Decision:** Rejected / deferred pending maintainer decision (see also Decision 3).
- **Reason:** Per Rule 4, PostgreSQL (`Npgsql.EntityFrameworkCore.PostgreSQL`) remains the sole supported database. Subsystems coordinate directly through PostgreSQL guarantees — constraints, `FOR UPDATE SKIP LOCKED` claims, advisory locks, `LISTEN`/`NOTIFY`, and authoritative database clocks (`now()`) — and adding a second engine would require running every database, migration, upgrade-compatibility, and subsystem contract test suite on both engines.
- **Condition to reopen:** An explicit maintainer decision to add a second database engine, with commitment to maintain schema compatibility and run every database and contract test suite against both engines.

### NATS / SQS / Azure Service Bus messaging drivers
- **Decision:** Defer.
- **Reason:** PostgreSQL provides the zero-extra-infrastructure multi-node default, and `Kern.Redis` (PR #48) now exercises the optional external backplane model across four pluggable driver interfaces (`IRealtimeBackplane`, `IKernCacheStore`, `IRateLimitStore`, and `IAuthSessionStore`). Adding NATS, AWS SQS, or Azure Service Bus drivers before those interfaces are proven in production risks locking in premature abstractions and expanding infrastructure and contract-test matrices.
- **Condition to reopen:** `Kern.Redis` (PR #48) has validated the pluggable driver interfaces (`IRealtimeBackplane`, `IKernCacheStore`, `IRateLimitStore`, `IAuthSessionStore`) in production and a concrete deployment requires NATS, SQS, or Azure Service Bus (along with any needed `IQueueDriver` messaging contract validation).
