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

> **Do not truncate or recreate Kern subsystem tables** (`kern_auth_sessions`, `kern_data_protection_keys`, `kern_api_tokens`, `kern_auth_tokens`, `kern_auth_totp`, `kern_auth_recovery_codes`, `kern_auth_passkeys`, `kern_auth_passkey_challenges`, `kern_jobs`, `kern_failed_jobs`, `kern_job_batches`, `kern_job_batch_items`, `kern_schedules`, `kern_workflow_runs`, `kern_workflow_steps`, `kern_workflow_tokens`, `kern_agent_sessions`, `kern_cache_entries`, `kern_rate_limits`, `kern_locks`, `kern_outbox_messages`, `kern_idempotency_keys`, `kern_notifications`, `kern_notification_preferences`, `kern_pending_uploads`, `kern_webhook_endpoints`, `kern_webhook_deliveries`, `kern_feature_flags`) during an upgrade.

## 2. Additive EF Core migrations and subsystem schemas

Run your application's EF Core migration commands **before** starting new web or worker nodes:

```bash
kern db:status
kern db:migrate
kern db:status
```

Keep application migrations strictly additive during rolling upgrades (add nullable columns or columns with defaults, add new tables/indexes concurrently where appropriate, and defer destructive drops or renames to a follow-up deploy after all old nodes have stopped).

Kern's built-in subsystem schemas are created and verified idempotently at startup using a lock-free `to_regclass(...)` fast-path before falling back to a transaction-scoped PostgreSQL advisory lock (`pg_advisory_xact_lock`). Once all expected tables and indexes exist, starting upgraded nodes does **not** take DDL `ShareLock` locks against live DML traffic on older nodes. When a new release adds new tables to an existing subsystem (for example, `kern_api_tokens` and `kern_auth_tokens` under `Kern.Auth`), the upgraded node acquires only that subsystem's advisory lock and executes `CREATE TABLE IF NOT EXISTS` / `CREATE INDEX IF NOT EXISTS`, preserving all existing rows while older nodes keep serving traffic.

| Subsystem | PostgreSQL tables | Advisory lock ID |
| --- | --- | --- |
| Queues (`Kern.Jobs`) | `kern_jobs`, `kern_failed_jobs` | `739182645` |
| Workflows (`Kern.Jobs.Workflows`) | `kern_workflow_runs`, `kern_workflow_steps`, `kern_workflow_tokens` | `739182646` |
| AI agent sessions (`Kern.AI`) | `kern_agent_sessions` | `739182647` |
| Auth & Data Protection (`Kern.Auth`) | `kern_auth_sessions`, `kern_data_protection_keys`, `kern_api_tokens`, `kern_auth_tokens` | `739182648` |
| Cache (`Kern.Cache`) | `kern_cache_entries` | `739182649` |
| Rate limiting (`Kern.RateLimiting`) | `kern_rate_limits` | `739182650` |
| Schedules (`Kern.Jobs.Scheduling`) | `kern_schedules` | `739182651` |
| Transactional outbox (`Kern.Data.Outbox`) | `kern_outbox_messages` | `739182652` |
| Distributed locks (`Kern.Data.Locks`) | `kern_locks` | `739182653` |
| Job batches & chains (`Kern.Jobs.Batches`) | `kern_job_batches`, `kern_job_batch_items` | `739182654` |
| HTTP idempotency (`Kern.Data.Idempotency`) | `kern_idempotency_keys` | `739182655` |
| Notifications (`Kern.Data.Notifications`) | `kern_notifications`, `kern_notification_preferences` | `739182656` |
| Pending uploads (`Kern.Storage.Uploads`) | `kern_pending_uploads` | `739182657` |
| Webhooks (`Kern.Data.Webhooks`) | `kern_webhook_endpoints`, `kern_webhook_deliveries` | `739182658` |
| Auth MFA & passkeys (`Kern.Auth`) | `kern_auth_totp`, `kern_auth_recovery_codes`, `kern_auth_passkeys`, `kern_auth_passkey_challenges` | `739182659` |
| Feature flags (`Kern.Data.Features`) | `kern_feature_flags` | `739182660` |

The remaining packages own **no** PostgreSQL tables:

- `Kern.Data` runs your application's EF Core `DbContext` migrations (and optionally hosts `KernOutboxPackage` for `kern_outbox_messages`, `KernLocksPackage` for `kern_locks`, `KernIdempotencyPackage` for `kern_idempotency_keys`, `KernNotificationsPackage` for `kern_notifications` and `kern_notification_preferences`, and `KernFeatureFlagsPackage` for `kern_feature_flags`).
- `Kern.Realtime` uses PostgreSQL `LISTEN`/`NOTIFY` pub/sub channels without persistent tables.
- `Kern.Mail` dispatches transactional email through `Kern.Jobs` (`kern_jobs` / `kern_failed_jobs`).
- `Kern.Storage` stores objects in S3-compatible storage, local disk, or memory, and optionally persists direct presigned upload records in `kern_pending_uploads` when `PostgresConnectionString` is configured.
- `Kern.Contrib.Admin` (in [`antosubash/kern-contrib`](https://github.com/antosubash/kern-contrib)) is a Blazor SSR operational dashboard backed by the existing subsystem stores.
- `Kern.Observability`, `Kern.Redis`, `Kern.Verify`, `Kern.Core`, `Kern.Inertia`, `Kern.Generators`, and `Kern.Cli` own no PostgreSQL tables.

## 3. Graceful worker draining

Queue, workflow, and schedule workers claim work with `FOR UPDATE SKIP LOCKED` and fence updates with `lease_token`, so you can roll workers independently of web nodes:

1. Send `SIGTERM` to each old worker instance (`kern queue:work`) and wait for its graceful shutdown window so in-flight jobs and workflow steps finish and acknowledge cleanly.
2. If a worker is terminated abruptly after the grace period, its lease expires on the authoritative PostgreSQL clock and another node reaps and re-processes the job or replays the workflow from the last committed step in `kern_workflow_steps`.
3. Start the upgraded worker instances and confirm they begin draining queues and evaluating recurring schedules without deadlocks or schema errors.

## 4. Rolling web node upgrade

Upgrade your application code, tooling, and frontend assets, then roll web nodes one batch at a time behind your load balancer:

1. **Update `Kern.*` NuGet packages** in your project (or `Directory.Packages.props` if using Central Package Management) to the target release `<version>`:

   ```bash
   dotnet add package Kern.Core --version <version>
   ```

   Repeat for each installed package:

   - **Core & web:** `Kern.Core`, `Kern.Data`, `Kern.Jobs`, `Kern.Realtime`, `Kern.Auth`, `Kern.AI`, `Kern.Observability`, `Kern.Cache`, `Kern.RateLimiting`, `Kern.Inertia`, `Kern.Generators`
   - **Optional core packages:** `Kern.Mail`, `Kern.Storage`, `Kern.Redis`, `Kern.Verify` (and official contrib packages such as `Kern.Contrib.Admin` from `antosubash/kern-contrib`)

   If you previously wired `Kern.AI` manually with `AddKernAI` / `AddKernAICommands`, you can switch to `KernAIPackage` under `options.Packages.Add(...)` so every subsystem uses the same `IKernPackage` registration and deferred startup validation model.

2. **Update the `kern` CLI tool (`Kern.Cli`):**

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

5. **Roll web nodes sequentially (side-by-side overlap).** Because all nodes share `kern_auth_sessions`, `kern_data_protection_keys`, `kern_jobs`, `kern_workflow_runs`, `kern_agent_sessions`, `kern_cache_entries`, `kern_rate_limits`, and `LISTEN`/`NOTIFY` realtime broadcasts through PostgreSQL, users require no sticky sessions and remain signed in while old and new nodes overlap. Wait for each new node to pass `GET /up` before draining the next old node.

## 5. Post-upgrade verification checklist

After all web and worker nodes are running the new build, verify health and every enabled subsystem:

- [ ] `GET /up` returns HTTP `200` (`Healthy`) on every web node.
- [ ] `kern info` reports the expected SDK, project path, and installed `kern` CLI details.
- [ ] `kern route:list` shows all expected HTTP endpoints without missing or duplicate routes.
- [ ] `kern db:status` reports all EF Core migrations as `Applied` and zero `Pending`.
- [ ] `kern schedule:list` (when recurring schedules are registered) confirms schedules persisted in `kern_schedules`.
- [ ] `kern auth:tokens` (when API tokens are enabled) confirms `kern_api_tokens` is readable and active tokens resolve.
- [ ] `kern ai:sessions` (when `Kern.AI` is installed) confirms persisted sessions in `kern_agent_sessions` are intact.
- [ ] `kern mail:info` (when `Kern.Mail` is installed) confirms the configured sender and transport.
- [ ] `kern storage:info` (when `Kern.Storage` is installed) confirms the active storage backend and limits.
- [ ] `kern telemetry:info` (when `Kern.Observability` is installed) confirms registered sources, meters, and redaction settings.
- [ ] `kern cache:stats` (when `Kern.Cache` is installed) confirms connectivity to `kern_cache_entries` and expected entry counts.
- [ ] `kern ratelimit:list` (when `Kern.RateLimiting` is installed) confirms active fixed-window buckets are readable from `kern_rate_limits`.
- [ ] `kern lock:list` (when `KernLocksPackage` is installed) confirms active locks and fencing tokens are readable from `kern_locks`.
- [ ] `kern idempotency:prune` (when `KernIdempotencyPackage` is installed) completes cleanly against `kern_idempotency_keys`.
- [ ] An authenticated session created **before** the upgrade stays valid on new nodes, and a session created on a new node stays valid on still-running old nodes during rollout (confirming `kern_data_protection_keys` and `kern_auth_sessions` remain compatible).
- [ ] Jobs enqueued **before** the upgrade drain cleanly on upgraded workers (and jobs enqueued by new nodes remain claimable by old workers during rollout).

## Rehearsing upgrades before release

Per Rule 40, rehearse upgrades against an isolated copy of production-shaped data before deploying:

1. **Automated compatibility tests:** Kern's test suite verifies data durability and rolling-deploy invariants in:
   - `UpgradeCompatibilityTests.ExistingPostgresData_SurvivesRepeatedMigrationsAndStoreReinitialization` — seeds EF Core task rows, queue jobs, workflow runs, recurring schedules, AI agent sessions, Data Protection XML keys, auth sessions, API tokens, auth verification/reset tokens, cache entries, rate-limit buckets, distributed locks (`kern_locks`), transactional outbox messages (`kern_outbox_messages`), and HTTP idempotency keys (`kern_idempotency_keys`), then re-runs migrations and reinitializes every PostgreSQL store.
   - `UpgradeRollingDeployTests` — verifies two independent `WebApplication` hosts sharing one PostgreSQL database keep auth cookies valid and drain jobs bidirectionally, verifies additive DDL upgrades from legacy `kern_auth_sessions` / `kern_data_protection_keys` schemas preserve rows while creating `kern_api_tokens` and `kern_auth_tokens`, and verifies the lock-free `to_regclass(...)` fast-path completes immediately while uncommitted DML holds row locks across all primary tables.
2. **Side-by-side release rehearsal:** Restore the previously published `Kern.*` release into an isolated package cache (`dotnet restore --packages <isolated-dir>`) so local pack caches cannot mask the published binaries, seed live data on a temporary database, then start a second app built against the target release `<version>` alongside the old process. Verify bidirectional cookie auth, bidirectional job draining, intact workflow/AI/cache/rate-limit state, and additive creation of any newly introduced tables before dropping the temporary database and rehearsal directory.
