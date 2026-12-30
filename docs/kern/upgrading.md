# Upgrading

This guide walks through a zero-downtime upgrade of a multi-node Kern application backed by PostgreSQL (Rule 40). Every Kern runtime subsystem stores shared state in PostgreSQL using idempotent, additive schemas and fenced leases, so older and newer nodes can overlap safely during a rolling deploy.

## 1. Pre-upgrade backup and key preservation

Before applying migrations or rolling containers, take a full PostgreSQL backup so you can verify recovery or restore if needed:

```bash
pg_dump --format=custom --no-owner --no-privileges \
  --file="kern-pre-upgrade-$(date -u +%Y%m%dT%H%M%SZ).dump" \
  "$DATABASE_URL"
```

Keep the existing database volume and **preserve `kern_data_protection_keys`**. Active authentication cookies and antiforgery tokens are protected by the XML keys stored in `kern_data_protection_keys`; dropping or rotating away those keys during a deploy signs out active users and breaks rolling deploys where old and new web nodes serve traffic side by side.

> **Do not truncate or recreate Kern subsystem tables** (`kern_auth_sessions`, `kern_data_protection_keys`, `kern_jobs`, `kern_failed_jobs`, `kern_workflow_runs`, `kern_workflow_steps`, `kern_workflow_tokens`, `kern_agent_sessions`, `kern_cache_entries`, `kern_rate_limits`) during an upgrade.

## 2. Additive EF Core migrations and subsystem schemas

Run your application's EF Core migration commands **before** starting new web or worker nodes:

```bash
kern db:status
kern db:migrate
kern db:status
```

Keep application migrations strictly additive during rolling upgrades (add nullable columns or columns with defaults, add new tables/indexes concurrently where appropriate, and defer destructive drops or renames to a follow-up deploy after all old nodes have stopped).

Kern's built-in subsystem schemas are created and verified idempotently at startup using a lock-free `to_regclass(...)` fast-path before falling back to a transaction-scoped PostgreSQL advisory lock (`pg_advisory_xact_lock`). Once tables and indexes exist, starting upgraded nodes does **not** take DDL `ShareLock` locks against live DML traffic on older nodes:

| Subsystem | PostgreSQL tables | Advisory lock ID |
| --- | --- | --- |
| Queues (`Kern.Jobs`) | `kern_jobs`, `kern_failed_jobs` | `739182645` |
| Workflows (`Kern.Jobs.Workflows`) | `kern_workflow_runs`, `kern_workflow_steps`, `kern_workflow_tokens` | `739182646` |
| AI agent sessions (`Kern.AI`) | `kern_agent_sessions` | `739182647` |
| Auth & Data Protection (`Kern.Auth`) | `kern_auth_sessions`, `kern_data_protection_keys` | `739182648` |
| Cache (`Kern.Cache`) | `kern_cache_entries` | `739182649` |
| Rate limiting (`Kern.RateLimiting`) | `kern_rate_limits` | `739182650` |

## 3. Graceful worker draining

Queue and workflow workers claim work with `FOR UPDATE SKIP LOCKED` and fence updates with `lease_token`, so you can roll workers independently of web nodes:

1. Send `SIGTERM` to each old worker instance (`kern queue:work`) and wait for its graceful shutdown window so in-flight jobs and workflow steps finish and acknowledge cleanly.
2. If a worker is terminated abruptly after the grace period, its lease expires on the authoritative PostgreSQL clock and another node reaps and re-processes the job or replays the workflow from the last committed step in `kern_workflow_steps`.
3. Start the upgraded worker instances and confirm they begin draining queues without deadlocks or schema errors.

## 4. Rolling web node upgrade

Upgrade your application code, tooling, and frontend assets, then roll web nodes one batch at a time behind your load balancer:

1. **Update `Kern.*` NuGet packages** in your project (or `Directory.Packages.props` if using Central Package Management) to the target release `<version>`:

   ```bash
   dotnet add package Kern.Core --version <version>
   ```

   Repeat for each installed subsystem package (`Kern.Data`, `Kern.Jobs`, `Kern.Realtime`, `Kern.Auth`, `Kern.AI`, `Kern.Observability`, `Kern.Cache`, `Kern.RateLimiting`, `Kern.Inertia`, `Kern.Generators`).

   If you previously wired `Kern.AI` manually with `AddKernAI` / `AddKernAICommands`, you can switch to `KernAIPackage` under `options.Packages.Add(...)` so every subsystem uses the same `IKernPackage` registration and deferred startup validation model.

2. **Update the `kern` CLI tool:**

   ```bash
   dotnet tool update --global Kern.Cli --version <version>
   ```

   (Or omit `--global` if using a local tool manifest.)

3. **Regenerate TypeScript prop definitions** (if your app registers the `types:generate` command like `Kern.Playground`):

   ```bash
   dotnet build
   kern types:generate
   ```

4. **Verify types, lint rules, and rebuild Vite assets** (for Inertia apps):

   ```bash
   npm ci
   npm run types:check
   npm run check
   npm run build
   ```

5. **Roll web nodes sequentially.** Because all nodes share `kern_auth_sessions`, `kern_data_protection_keys`, `kern_cache_entries`, `kern_rate_limits`, and `LISTEN`/`NOTIFY` realtime broadcasts through PostgreSQL, users require no sticky sessions and remain signed in as instances swap over. Wait for each new node to pass `GET /up` before draining the next old node.

## 5. Post-upgrade verification checklist

After all web and worker nodes are running the new build, verify health and every enabled subsystem:

- [ ] `GET /up` returns HTTP `200` (`Healthy`) on every web node.
- [ ] `kern info` reports the expected SDK, project path, and installed `kern` CLI details.
- [ ] `kern route:list` shows all expected HTTP endpoints without missing or duplicate routes.
- [ ] `kern db:status` reports all EF Core migrations as `Applied` and zero `Pending`.
- [ ] `kern telemetry:info` (when `Kern.Observability` is installed) confirms registered sources, meters, and redaction settings.
- [ ] `kern cache:stats` (when `Kern.Cache` is installed) confirms connectivity to `kern_cache_entries` and expected entry counts.
- [ ] `kern ratelimit:list` (when `Kern.RateLimiting` is installed) confirms active fixed-window buckets are readable from `kern_rate_limits`.
- [ ] An authenticated session created **before** the upgrade stays valid after the rollout (confirming `kern_data_protection_keys` and `kern_auth_sessions` were preserved).
- [ ] Any jobs or workflow runs enqueued **before** the upgrade finish cleanly on the upgraded workers.

## Rehearsing upgrades before release

Per Rule 40, test upgrades against an isolated copy of real data before rolling out to production. Kern's own test suite includes `UpgradeCompatibilityTests.ExistingPostgresData_SurvivesRepeatedMigrationsAndStoreReinitialization`, which seeds EF Core task rows, queue jobs, workflow runs, Data Protection XML keys, auth sessions, cache entries, and rate-limit buckets, then re-runs migrations and reinitializes every PostgreSQL store to assert all persisted data survives intact.
