# Kern — Agent Instructions

**Kern** is an opinionated, batteries-included C# / .NET 11 monolith framework modeled on **Laravel Go** (`laravel/go-framework`). It wraps ASP.NET Core Minimal APIs, EF Core (PostgreSQL), Blazor SSR (minimal JS & CSS), Inertia.js, SignalR, and `Microsoft.Extensions.AI` with explicit single-file wiring, zero-boilerplate defaults, and compile-time safety.

Read [RULES.md](RULES.md), [REVIEW.md](REVIEW.md), and [docs/decisions.md](docs/decisions.md) before proposing or making changes.

## Project layout

- `src/Kern.Core/` — Application host (`KernApp`, `KernOptions`), explicit single-file wiring, startup validation, routing inspection, Blazor SSR support (`RazorComponentResult` + minimal CSS/JS conventions), typed input/validation, `IKernPackage` extensibility, `KernDiagnostics`, and built-in console command dispatch.
- `src/Kern.Data/` — PostgreSQL data layer (`AddKernPostgres`, `KernPostgresValidator`, `KernPostgresHealthCheck`, `db:migrate`, `db:status`, `KernPostgresTestDatabase`).
- `src/Kern.Jobs/` — Multi-node durable queues (`FOR UPDATE SKIP LOCKED`, fenced leases), replay-journaled multi-day workflows, node-local `KernTick`, and `queue:*` / `workflow:*` commands.
- `src/Kern.Mail/` — Multi-node transactional email (`KernMailPackage`, `IKernMailer`, `IMailTransport`, `SendMailJob` over `Kern.Jobs`, Blazor SSR `HtmlRenderer` templates, `MailKit` SMTP + `IHttpClientFactory` HTTP API transports, `InMemoryMailTransport`) and `mail:info` / `mail:test` commands.
- `src/Kern.Realtime/` — Multi-node SignalR broadcasting over PostgreSQL `LISTEN`/`NOTIFY` (`IRealtimeBackplane`, fail-closed channel authorization, and Inertia `.Live()` bridge).
- `src/Kern.Auth/` — Multi-node cookie authentication (`ITicketStore` with SHA-256 session hashes), PostgreSQL Data Protection key ring, cross-node SignalR revocation, and `auth:*` commands.
- `src/Kern.AI/` — Multi-node AI agents (`Microsoft.Extensions.AI`, `Microsoft.Agents.AI`, MCP tools), PostgreSQL `AgentSession` store, `WorkflowRun.RunAgentAsync` approvals, and `ai:*` commands.
- `src/Kern.Observability/` — OpenTelemetry SDK package (`KernObservabilityPackage`, OTLP export, Rule 14 redaction) over zero-dependency `KernDiagnostics` sources/meters, plus `telemetry:info`.
- `src/Kern.Cache/` — Multi-node `HybridCache` L1 + PostgreSQL L2 `IDistributedCache` (`KernCachePackage`, `IKernCacheStore`) and `cache:*` commands.
- `src/Kern.RateLimiting/` — Multi-node ASP.NET Core `RateLimiter` over PostgreSQL fixed-window counters (`KernRateLimitingPackage`, `IRateLimitStore`) and `ratelimit:*` commands.
- `src/Kern.Storage/` — Multi-node object and file storage (`KernStoragePackage`, `IKernStorage`, `S3Storage` over `AWSSDK.S3`, `LocalFileStorage`, `InMemoryStorage`) with strict key/MIME/size validation, signed URLs, and `storage:info` / `storage:check` commands.
- `src/Kern.Redis/` — Optional Redis backplane drivers (`KernRedisPackage`, `RedisRealtimeBackplane`, `RedisCacheStore`, `RedisRateLimitStore`, `RedisAuthSessionStore`, `KernRedisHealthCheck`) over `StackExchange.Redis` for high-throughput clusters.
- `src/Kern.Admin/` — Fail-closed zero-JS Blazor SSR operational dashboard (`KernAdminPackage`, `KernAdminSnapshotService`, `KernAdminRedactor`, `/vendor/kern-admin/` assets) built on shared Rule 16 UI primitives (`Kern.Core.UI`, `/vendor/kern-ui/kern-ui.css`).
- `src/Kern.Generators/` — Roslyn `IIncrementalGenerator` emitting strict compile-time TypeScript `.d.ts` prop definitions from `[KernProps]` types.
- `src/Kern.Inertia/` — Inertia v3 protocol (`IResult`, composable `InertiaProp`, middleware, `[KernProps]` attribute) and Vite dev/manifest integration.
- `src/Kern.Cli/` — The `kern` global `dotnet tool` (`kern new [--ssr|--inertia]`, `kern dev`, `kern info`, `kern verify`, and passthrough to app commands like `kern route:list`).
- `src/Kern.Testing/` — Test-runner-agnostic integration testing helpers (`KernTestApp<TEntryPoint>`, `KernTestAppOptions`, `KernAssertionException`, `FakeTimeProvider` wiring, `UsePostgres` isolation, provider-agnostic `ActingAsAsync`, scoped fake assertions for Mail/Jobs/Storage/Realtime, and Inertia response assertions).
- `src/Kern.Verify/` — Verification framework (`KernVerifyPackage`, built-in framework verifiers, fail-closed Endpoint Auth & Role Access Matrix, declarative `*.verify.json` specs, and headless Playwright UI verification).
- `samples/Kern.Playground/` — Living reference monolith using Laravel Go's directory conventions (`Bootstrap/AppOptions.cs`, `Routes/`, `Handlers/`, `Resources/views/`, `Resources/js/pages/`). Every feature is finished only when `Kern.Playground` uses it.
- `tests/Kern.Tests/` — Unit, protocol, CLI, and `WebApplicationFactory` integration tests, plus plain-request benchmarks against raw ASP.NET Core Minimal APIs.
- `docs/decisions.md` — Architecture decisions, package approvals, and rejected ideas.
- `changelog.d/` — One file per changelog entry, joined at release.

## Rules that must hold

See [RULES.md](RULES.md) for the full numbered rulebook. In particular:

**Core, wiring and scope**

- Own only the core: app, wiring, scope and routing. For everything else, look in order: .NET / ASP.NET Core standard library, a package already installed, a new package, own code.
- Use a package's own API. Do not wrap it only to rename it.
- Keep no global or static mutable state. Every request, job and test gets its own scope.
- Design every subsystem to be **multi-node safe by default**: stateless web and worker nodes, shared backing storage (no sticky sessions or node-local durable state), fenced leases, authoritative database clocks across nodes, and driver interfaces so external backplanes can plug in later.
- Keep all application wiring in one file (`Bootstrap/AppOptions.cs`). Collect and report every startup problem at once before the first request.
- Refuse or warn about anything that isn't understood: settings, options, input fields and names. Never ignore it silently.
- Add a setting only when two real uses need different values, and give it a safe default.

**Data and security**

- PostgreSQL (`Npgsql.EntityFrameworkCore.PostgreSQL`) is the single database until the maintainer decides to add a second.
- Put guarantees in the layer that can enforce them (e.g., database constraints, strict JSON deserializers, compiler types).
- When a change handles a secret or private field, check every way out: responses, logs, traces, error pages, queues, live connections and admin screens.
- Never log a password, session, token or key. No secrets or personal data in the repository, tests or samples.

**Code**

- Target `net11.0` (C# 15) with `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, `EnableNETAnalyzers=true`, `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild=true`, `TreatWarningsAsErrors=true`, and `Microsoft.CodeAnalysis.BannedApiAnalyzers` (`BannedSymbols.txt`).
- Format C# with `dotnet format` (`.editorconfig`); lint/format JS & TypeScript with `@biomejs/biome` (`npm run check` with `--error-on-warnings`) and strict TypeScript 7 (`npm run types:check`).
- Hard cap of **600 lines per non-generated source file** (`.cs`, `.razor`, `.ts`, `.tsx`, `.js`, `.jsx`, `.css`), enforced by `Directory.Build.targets` and `scripts/check-file-lines.sh`.
- Use `async`/`await` end-to-end and propagate `CancellationToken` through every I/O boundary.
- Never use `Task.Result`, `Task.Wait()`, `.GetAwaiter().GetResult()`, `async void`, direct `new HttpClient()`, or `DateTime.Now`/`DateTime.UtcNow` in framework code (inject `TimeProvider`).
- Prefer explicit registration and C# Source Generators over runtime reflection scanning (`Assembly.GetTypes()`).
- Follow C# naming conventions. Name files and tests after their subject, never after a phase, round or ticket. Comments say *why*, not *what*.

**Dependencies**

- Always use the latest stable versions via Central Package Management (`Directory.Packages.props`) and `samples/Kern.Playground/package.json`.
- Add a package only if it is widely used, released in the last 12 months, and has a compatible license. Record the reason in `docs/decisions.md`.

## Starting a feature

A bug fix needs none of this.

- Finish one feature before starting the next. A feature is finished when `samples/Kern.Playground` uses it, all checks pass, and benchmarks have been run.
- Always run benchmarks after creating a new feature to verify there are no performance regressions (and add or update benchmarks when a feature introduces a new hot path).
- Read `docs/decisions.md` and the current plan before designing changes.
- Ask the user only what changes the goal or scope, cannot be undone, costs money, needs a new account or real data, or trades away security or privacy. Ask it all at once with your recommendation.
- Decide internal names, file layout, tests and small wording yourself.

## Tests

- Write the failing test first when fixing a bug; every bug fix must include a test that fails without it.
- Test bad input as well as good input: blank, wrong type, unknown fields, too long, too large.
- Every subsystem has a fake for tests; all drivers pass one shared set of tests.
- Give each test process its own database so tests can run in parallel.
- Always run benchmarks after creating new features and measure plain-request speed against raw ASP.NET Core Minimal APIs; profile before optimizing.
- Never skip or weaken a test to make it pass.

### Commands

| Run | In | To |
| --- | --- | --- |
| `dotnet restore` | root | restore NuGet packages |
| `dotnet build --no-restore -warnaserror` | root | compile and check types/analyzers |
| `dotnet format --verify-no-changes` | root | verify code formatting |
| `dotnet test --no-build` | root | run all unit and integration tests |
| `dotnet run --project samples/Kern.Playground` | root | run the playground web server |
| `dotnet run --project samples/Kern.Playground -- route:list` | root | list registered playground routes |
| `npm ci` | `samples/Kern.Playground` | install frontend packages |
| `npm run types:check` and `npm run build` | `samples/Kern.Playground` | typecheck and build Vite assets |

## Pull requests, review and ship

- Keep each pull request small and about one thing. Agree on a written plan before a feature that needs several.
- Branch from `main`. Write titles as plain statements, such as "Add Inertia v3 protocol middleware".
- Say what changed, why, and what you checked (and explain any broken rule from `RULES.md`).
- Add a changelog entry file in `changelog.d/` for user-facing changes using a descriptive subject name (e.g., `kern-mail.md`), not a numeric prefix, so parallel PRs never collide (Rule 34).
- Review the full diff against its base using [REVIEW.md](REVIEW.md). Fix every Important finding and every other case of the same bug, then review what changed (at most three rounds).
- Post a short review summary: rounds, what was fixed, what was left. Never describe an unfixed security hole in public; tell the maintainer privately.
- Merge only when the review is clean, all checks pass, and the maintainer approves.
- Never publish a release without the maintainer's explicit go-ahead.

## Working alongside others

- Write shared interfaces and standards before splitting parallel work.
- Give each agent its own files; name one owner for every shared file.
- Do not push to a branch or modify a pull request or claim that is not yours.

## Choosing a model

| Model | Use it for |
| --- | --- |
| Small | Searches, lookups, mechanical edits |
| Medium (default) | Ordinary features, fixes, tests, documentation, reviews |
| Strongest | Architecture, security, concurrency, stored data and migrations, and problems the medium model could not solve |
