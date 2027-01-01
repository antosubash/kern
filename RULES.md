# Rules for this project

These rules are for people and coding agents. If a rule has to be broken, say so and why in the pull request.

## Project

- **Goal:** Build Kern, an opinionated, batteries-included C# / .NET 11 monolith framework modeled on Laravel Go that pairs ASP.NET Core Minimal APIs, EF Core, Blazor SSR (minimal JS & CSS), Inertia.js, SignalR, and `Microsoft.Extensions.AI` with explicit wiring, zero-boilerplate defaults, and compile-time safety.
- **Out of scope:** Custom HTTP server (always use ASP.NET Core/Kestrel), MVC Controllers or legacy Razor Pages scaffolding, custom template engine (use Blazor SSR), custom ORM (always use EF Core), microservices/service-mesh orchestration, and multi-database support before the primary database is complete.
- **Rule for new requests:** Every feature and subsystem must be **multi-node safe by default** — able to scale horizontally across multiple web and worker machines with zero sticky sessions, zero single-node in-memory state assumptions, authoritative database clocks, and fenced leases — while still runnable locally on one machine with no external paid services required (local PostgreSQL for durable drivers; in-memory fakes only for tests and zero-config local dev).
- **Language and version:** C# 15 / .NET 11 (`net11.0`, SDK `11.0.x`), plus TypeScript / Node.js 22 for the Inertia + Vite frontend.
- **Database:** PostgreSQL (via EF Core + `Npgsql.EntityFrameworkCore.PostgreSQL`) until the maintainer decides to add a second database.
- **Commands to install, lint, check types, test and run:**
  - Install: `dotnet restore` (and `npm ci` inside `samples/Kern.Playground`)
  - Format / lint: `dotnet format --verify-no-changes`, `dotnet build -warnaserror`, `bash scripts/check-file-lines.sh`, and `npm run check` in `samples/Kern.Playground`
  - Check types: `dotnet build --no-restore` (and `npm run types:check` in `samples/Kern.Playground`)
  - Test: `dotnet test --no-build`
  - Run: `dotnet run --project samples/Kern.Playground` (or `kern dev`)

## Scope

1. Build only what the goal covers. If a request is out of scope, stop and ask.
2. Finish one feature before starting the next. A feature is finished when `samples/Kern.Playground` uses it, all checks pass, and benchmarks have been run — not when its code is merged.
3. Add a setting only when two real uses need different values. Give it a safe default.
4. Support one database until the maintainer decides to add a second. From then on, run every database test on both.

### Core vs. Contrib

Kern is split across two repositories with a strict boundary: **`antosubash/kern` is the framework; [`antosubash/kern-contrib`](https://github.com/antosubash/kern-contrib) holds official feature-specific and domain-specific modules.**

- **Belongs in `kern` (core framework):** the spine (`Kern.Core`, `Kern.Cli`, `Kern.Generators`, `Kern.Testing`, `Kern.Verify`), foundational web and infrastructure primitives (`Kern.Data`, `Kern.Jobs`, `Kern.Auth`, `Kern.Realtime`, `Kern.Mail`, `Kern.Storage`, `Kern.Cache`, `Kern.RateLimiting`, `Kern.Inertia`, `Kern.Observability`, `Kern.AI`, `Kern.Redis`), Rule 16 shared UI primitives (`Kern.Core.UI`), and general-purpose extension hooks (`IKernPackage`, `KernPackageRegistrar`, `app.Builder<T>()`). Core never ships opinionated domain UIs or vertical domain tables, and never references `Kern.Contrib.*` at runtime.
- **Belongs in `kern-contrib` (official contrib packages):** opt-in `IKernPackage` modules (`Kern.Contrib.Admin` and future vertical modules such as teams, monitor, analytics, content, pages, sharing, ML) that ship their own opinionated UIs, routes, CSS, or domain tables. Every contrib package uses **only** `Kern.*` public APIs (zero `InternalsVisibleTo` or private plumbing).
- **When a hook is missing in `kern`:** add the general-purpose hook or primitive to `kern` first, then build the feature- or domain-specific module on top of it in `kern-contrib`.

## Own code or a package

5. Own only what needs to be Kern's: app, wiring, scope, routing, and cohesive monolith primitives where third-party packages conflict with Kern's multi-node, zero-global-state, or single-database model (record each rejection in `docs/decisions.md`). For everything else — especially protocols, drivers, and crypto — look in this order: standard library, a package already installed, a new package, own code.
6. Add a package only if it is widely used, released in the last 12 months and has a suitable license. Record the reason in `docs/decisions.md`.
7. Choose the data layer before building login, search or validation on it.
8. Use a package's own API. Don't wrap it only to rename it.

## Design

9. Keep no global or node-local mutable state. Each request, job and test gets its own scope. Shared or durable state (sessions, caches, rate limits, locks, queues, workflows, live broadcasts, and Data Protection keys) lives in shared backing storage so multiple web and worker nodes scale horizontally without sticky sessions.
10. Keep all application wiring explicit and centralized under `Bootstrap/AppOptions.cs` (splitting into `Bootstrap/` partial files or helper methods if a large monolith approaches the 600-line file cap, with `Bootstrap/AppOptions.cs` as the single entry point). Report every startup problem at once, before the first request.
11. Refuse or warn about anything that isn't understood: settings, options, input fields and names. Never ignore it silently.
12. When the same kind of problem appears a second time, fix it in the core and add a check that covers every place.
13. Put a guarantee in the layer that can enforce it. For example, let the database refuse writes instead of searching the SQL for them, use atomic `FOR UPDATE SKIP LOCKED` claims, fencing tokens on worker leases, optimistic concurrency checks, and authoritative database clocks instead of host clocks across nodes.
14. When a change handles a secret or private field, check every way out: responses, logs, traces, error pages, queues, live connections and admin screens.
15. When a login ends, end everything that was opened with it.
16. Before the second package that draws pages, settle theme, languages, time zones, phone layout, expired logins and conflict messages. Reuse them everywhere.
17. Follow the language's naming conventions. Name files and tests after their subject, never after a phase, round or ticket.

### Multi-node defaults

- **Stateless nodes:** Any web or worker machine can start, stop, crash, or restart at any time without losing committed work or pinning users to a node.
- **Shared backing store & pluggable drivers:** Coordinate cross-node state through PostgreSQL by default behind driver interfaces (`IQueueDriver`, `IWorkflowStore`, etc.) so external backplanes (Redis, NATS, SQS, SignalR backplane) can swap in without changing application code.
- **Fenced leases & authoritative clock:** Cross-node leases, retries, heartbeats, and acknowledgements use fencing tokens (e.g., `lease_token`) and the database (or Redis `TIME`) clock in production, falling back to `TimeProvider` only in tests.
- **Node-local vs cluster-wide work:** In-process timers (`KernTick`) run on every node for local tasks (such as flushing process-local metrics). Work that must execute once across the fleet goes through a deduplicated durable queue or workflow.

## Tests

18. Every bug fix has a test that fails without the fix.
19. Every subsystem has a fake for tests. All its drivers pass one shared set of tests.
20. Test bad input as well as good input: blank, wrong type, unknown fields, too long, too large.
21. Give each test process its own database, so that tests can run in parallel.
22. Test the examples and steps in the guides by running them.
23. Measure the speed of a plain request from the first week, against raw ASP.NET Core Minimal APIs, and always run benchmarks after creating new features. Profile before optimizing.
24. Before calling a queue finished, test it with a large backlog, multiple concurrent workers, killed workers (including stale-lease fencing), and a database restart.

## Pull requests and reviews

25. Make each pull request about one thing and small enough to read in one sitting. Agree on a written plan before a feature that needs several.
26. Review every pull request once in full, for bugs, maintainability and reuse. Post the result on the pull request.
27. Only Important findings block a merge: wrong results, lost data, weaker security, an undocumented breaking change, a broken rule from this file, or a blocking UI/accessibility defect defined in `REVIEW.md`.
28. Fix every Important finding and every other case of the same bug. Review at most three rounds, and in rounds two and three only what changed.
29. If two rounds find the same kind of hole, stop patching. Change the design or drop the feature.
30. Merge only when the review is clean and all checks pass. The maintainer approves each merge.
31. Never describe an unfixed security hole in a public place. Tell the maintainer privately.

## Working in parallel

32. Write the shared interfaces and standards before splitting the work.
33. Give each agent its own files. Name one owner for every shared file.
34. Put each changelog entry in its own file in `changelog.d/` using a descriptive subject name (e.g., `kern-mail.md`, never a numeric prefix so parallel PRs do not collide), and join them at release.
35. Use a small model for searches and mechanical edits, a medium one by default, and the strongest for design, security, concurrency and stored data.
36. Record decisions and rejected ideas in `docs/decisions.md`, with the reason. Read it before proposing a change.

## Releases

37. Publish only when the maintainer says so.
38. Raise only the last number of the version unless the maintainer names another. Don't write a coming version number in the guides.
39. Run every release step except publishing (and release-time load testing, which runs in `release.yml`) in the normal CI checks via `scripts/release-dry-run.sh`.
40. Before a release, upgrade a real app that has data, and write down the steps.
41. After a release, build sample apps from the published packages and guides only. Report problems in one list, then group the fixes by the files they touch.

## Language rules (C# / .NET 11 & JS / TypeScript)

- **Hard 600-line file cap:** Every non-generated source file (`.cs`, `.razor`, `.ts`, `.tsx`, `.js`, `.jsx`, `.css`) must be **≤ 600 lines**, enforced at build time for `.cs`/`.razor` (`Directory.Build.targets`) and across all seven extensions in CI (`scripts/check-file-lines.sh`).
- **C# Formatter:** `dotnet format` with strict rules defined in `.editorconfig` (checked via `dotnet format --verify-no-changes`).
- **C# Linter & Analyzers:** `EnableNETAnalyzers=true`, `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild=true`, `TreatWarningsAsErrors=true`, and `Microsoft.CodeAnalysis.BannedApiAnalyzers` (`BannedSymbols.txt`) via `Directory.Build.props`.
- **C# Type checker:** `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`; no `#pragma warning disable` without an inline reason.
- **JS / TypeScript Type checker (`tsconfig.json`):** `strict`, `noUncheckedIndexedAccess`, `exactOptionalPropertyTypes`, `noImplicitReturns`, `noFallthroughCasesInSwitch`, `noUnusedLocals`, `noUnusedParameters`, `noPropertyAccessFromIndexSignature`, `verbatimModuleSyntax`, and `erasableSyntaxOnly` (checked via `npm run types:check`).
- **JS / TypeScript Linter & Formatter (`biome.json`):** `@biomejs/biome` with `preset: "recommended"` plus strict `suspicious`, `style`, `correctness`, and `a11y` rules set to `error` (`noExplicitAny`, `noConsole`, `noDebugger`, `noNonNullAssertion`, `useImportType`, `useConst`, `noUnusedImports`, `noUnusedVariables`, `useButtonType`, `useAltText`, `noLabelWithoutControl`), enforced via `npm run check` (`--error-on-warnings`).
- **Error handling:**
  - Use typed results (`IResult`, `ValidationProblemDetails`) for expected HTTP/domain errors; never use exceptions for normal control flow.
  - Collect and report all startup/wiring validation errors together before the server starts (Rule 10).
  - Never ignore unknown configuration keys, options, or unmapped JSON input fields silently (Rule 11).
- **Async code:**
  - Use `async`/`await` end-to-end and propagate `CancellationToken` through every I/O method.
  - Never block on async work.
- **Banned functions & patterns:**
  - *Enforced via `BannedSymbols.txt` across all projects:* `Task.Result`, `Task.Wait()`, `TaskAwaiter.GetResult()` (sync-over-async); `DateTime.Now`, `DateTime.UtcNow`, `DateTimeOffset.Now`, and `DateTimeOffset.UtcNow` (inject `TimeProvider`, and use authoritative DB/Redis clocks for cross-node production state per Rule 13); direct `new HttpClient()` (use `IHttpClientFactory`); and `Assembly.GetTypes()` (prefer explicit wiring or Source Generators).
  - *Enforced via analyzers & code review:* `async void` methods and mutable static/global state (Rule 9).
