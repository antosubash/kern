# Durable Background Queues & Ticks

`Kern.Jobs` provides a multi-node durable background job queue (`IKernQueue`, `KernQueueWorker`) backed by PostgreSQL (`PostgresQueueDriver`) with an in-memory fake (`InMemoryQueueDriver`) for tests and zero-config local development, plus node-local repeating timers (`KernTick`).

## Multi-Node Architecture

`Kern.Jobs` is designed for stateless web and worker nodes that can start, stop, or crash without sticky sessions or node-local durable state (Rules 9 and 13):

- **Atomic batch claiming:** Workers claim ready rows in a single CTE statement using `ORDER BY available_at, id FOR UPDATE SKIP LOCKED LIMIT @batchSize`, updating `reserved_until`, `reserved_by`, `lease_token`, and incrementing `attempts` in one round trip. Returned rows are sorted by `id` in memory because `UPDATE ... RETURNING` does not preserve the CTE's `ORDER BY`.
- **Fenced leases:** Every claim assigns a fresh `lease_token` via PostgreSQL `gen_random_uuid()`. `RenewLeaseAsync`, `AckAsync`, `ReleaseAsync`, and `FailAsync` all require `WHERE id = @id AND lease_token = @leaseToken`, so a stalled or crashed worker whose lease expired and was reclaimed cannot renew, acknowledge, release, or dead-letter another worker's execution.
- **Authoritative database clock:** `PostgresQueueDriver` computes `available_at`, `reserved_until`, `created_at`, and `failed_at` with PostgreSQL `now()` (and `make_interval(secs => ...)`) across all queries so host clock skew between nodes cannot trigger premature lease reaping or misordered delays. `KernJobsOptions.UseClientClock` substitutes the injected `TimeProvider` and is intended strictly for deterministic tests.
- **Immediate deletion on ack:** `AckAsync` deletes completed rows immediately (`DELETE FROM kern_jobs WHERE id = @id AND lease_token = @leaseToken`) so the active queue table stays small and scan times remain flat. Dead-lettering (`FailAsync`) deletes from `kern_jobs` and inserts into `kern_failed_jobs` inside one transaction.
- **Schema & HOT/autovacuum tuning:** `PostgresQueueSchema.EnsureAsync` guards DDL with a transaction-scoped advisory lock (`pg_advisory_xact_lock(739182645)`) so concurrent nodes cannot race on startup.
  - `kern_jobs` uses `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, and `autovacuum_analyze_scale_factor = 0.01` to support HOT updates and aggressive dead-tuple cleanup under high churn.
  - `CHECK (attempts >= 0)` and `CHECK (max_attempts > 0)` enforce attempt bounds in PostgreSQL.
  - Partial indexes keep hot paths compact:
    - `ix_kern_jobs_claim` on `kern_jobs (queue, available_at, id) WHERE reserved_until IS NULL`
    - `ix_kern_jobs_reap` on `kern_jobs (reserved_until) WHERE reserved_until IS NOT NULL`
    - `ux_kern_jobs_dedup` unique index on `kern_jobs (queue, deduplication_key) WHERE deduplication_key IS NOT NULL`
  - `kern_failed_jobs` stores dead-lettered jobs with `ix_kern_failed_jobs_failed_at` on `(failed_at DESC)`.
- **Single claimer + bounded channel:** `KernQueueWorker.RunAsync` runs one `ClaimLoopAsync` producer feeding a bounded `Channel<ReservedJob>` (`BoundedChannelFullMode.Wait`, `SingleWriter = true`, `SingleReader = false`, capacity `Math.Max(workerCount * 2, effectiveBatchSize)`) drained by `workerCount` concurrent `ConsumeLoopAsync` tasks. This minimizes lock contention on PostgreSQL while bounding in-flight memory per worker process.

## Wiring in `Bootstrap/AppOptions.cs`

Register jobs and CLI commands in `Bootstrap/AppOptions.cs` using `AddKernJobs`, `RegisterJob<TJob, THandler>`, and `AddKernJobCommands` (from `KernJobsExtensions` in `Kern.Jobs`):

```csharp
using Kern.Core;
using Kern.Jobs;
using Kern.Jobs.Ticks;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    ConfigureServices = services =>
    {
        services.AddKernJobs(jobs =>
        {
            jobs.PostgresConnectionString = databaseUrl;
            jobs.RegisterJob<SendWelcomeEmail, SendWelcomeEmailHandler>(
                name: "email.welcome",
                configure: job =>
                {
                    job.Queue = "emails";
                    job.MaxAttempts = 5;
                    job.Backoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];
                    job.Timeout = TimeSpan.FromSeconds(30);
                });

            jobs.Ticks.Add(new KernTick
            {
                Name = "metrics.flush",
                Every = TimeSpan.FromMinutes(1),
                RunOnShutdown = true,
                ExecuteAsync = async (sp, ct) =>
                {
                    // Process-local periodic work.
                    await Task.CompletedTask;
                },
            });
        });
    },
};

options.AddKernJobCommands();
```

`AddKernJobs`:

- Validates `KernJobsOptions` immediately via `KernJobsValidator.Validate`.
- Ensures `TimeProvider.System` is registered via `TryAddSingleton`.
- Registers `KernJobsOptions`, `KernJobRegistry`, `IKernQueue` (`KernQueue`), and `KernQueueWorker` as singletons.
- Registers each job's handler as scoped via `TryAddScoped(typeof(IKernJobHandler<>), registration.HandlerType)`.
- Registers `PostgresQueueDriver` when `PostgresConnectionString` is non-null, or `InMemoryQueueDriver` when it is `null`.
- Registers `KernTickHostedService` only when `options.Ticks.Count > 0`.

When `name` is omitted in `RegisterJob<TJob, THandler>`, it defaults to `(typeof(TJob).FullName ?? typeof(TJob).Name).ToLowerInvariant()`. The job's `Queue` starts as `KernJobsOptions.DefaultQueue` before `configure` runs.

## Configuration & Startup Validation

### `KernJobsOptions`

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `DefaultQueue` | `string` | `"default"` | Fallback queue name for registrations and worker commands. |
| `WorkerId` | `string` | `$"{Environment.MachineName}-{Guid.NewGuid():N}"` | Identifier written to `reserved_by` when claiming jobs. |
| `MaxConcurrency` | `int` | `4` | Concurrent consumer tasks in `RunAsync` (and parallelism cap in `ProcessOnceAsync`). |
| `BatchSize` | `int` | `8` | Maximum jobs claimed per `ReserveBatchAsync` call. |
| `Lease` | `TimeSpan` | `60s` (`TimeSpan.FromSeconds(60)`) | Duration a claimed job stays reserved before reaping. |
| `Heartbeat` | `TimeSpan` | `15s` (`TimeSpan.FromSeconds(15)`) | Lease renewal interval during job execution. Must be `< Lease`. |
| `ReapInterval` | `TimeSpan` | `15s` (`TimeSpan.FromSeconds(15)`) | Minimum interval between `ReapExpiredLeasesAsync` calls in `RunAsync`. |
| `IdlePollMin` | `TimeSpan` | `100ms` (`TimeSpan.FromMilliseconds(100)`) | Initial sleep when a claim returns no jobs. |
| `IdlePollMax` | `TimeSpan` | `2s` (`TimeSpan.FromSeconds(2)`) | Upper bound for exponential idle poll backoff. |
| `PostgresConnectionString` | `string?` | `null` | When set, uses `PostgresQueueDriver`; when `null`, uses `InMemoryQueueDriver`. |
| `UseClientClock` | `bool` | `false` | Uses injected `TimeProvider` instead of PostgreSQL `now()`. Tests only. |
| `Jobs` | `IList<KernJobRegistration>` | `[]` | Registered job definitions (populated by `RegisterJob`). |
| `Ticks` | `IList<KernTick>` | `[]` | Node-local repeating tasks hosted by `KernTickHostedService`. |

### `KernJobOptions`

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `Queue` | `string` | `"default"` | Target queue (initialized to `KernJobsOptions.DefaultQueue` inside `RegisterJob`). |
| `MaxAttempts` | `int` | `3` | Maximum attempts before moving a failing job to `kern_failed_jobs`. |
| `Backoff` | `IReadOnlyList<TimeSpan>` | `[10s, 60s]` | Per-attempt retry delay schedule; clamped to the last element for higher attempts. Empty means `TimeSpan.Zero`. |
| `Timeout` | `TimeSpan?` | `null` | Optional per-attempt execution timeout; triggers `TimeoutException` on exhaustion. |

### `KernJobsValidator`

`KernJobsValidator.Validate(KernJobsOptions options)` collects all problems and throws a single `KernStartupException` before the first request (Rule 10):

- `DefaultQueue`, `Jobs[i].Name`, `Jobs[i].Options.Queue`, and `Ticks[i].Name` must match `^[a-z][a-z0-9:._-]*$` (culture-invariant).
- `WorkerId` must not be null, empty, or whitespace.
- `MaxConcurrency` and `BatchSize` must be greater than `0`.
- `Lease`, `Heartbeat`, `ReapInterval`, and `IdlePollMin` must be greater than `TimeSpan.Zero`.
- `Heartbeat` must be strictly less than `Lease`.
- `IdlePollMax` must be greater than or equal to `IdlePollMin`.
- `PostgresConnectionString`, when non-null, must not be blank and is validated via `KernPostgresValidator.Validate` (secret-safe: never echoes raw connection string keys or values).
- `Jobs` entries must be non-null with unique case-insensitive `Name`, non-null and unique `JobType`, non-null `HandlerType`, non-null `Options`, `MaxAttempts > 0`, valid `Options.Queue`, non-null `Options.Backoff` containing no negative durations, and `Options.Timeout > TimeSpan.Zero` when set.
- `Ticks` entries must be non-null with unique case-insensitive `Name`, `Every > TimeSpan.Zero`, and non-null `ExecuteAsync`.

## Defining & Dispatching Jobs

Implement the marker interface `IKernJob` for your serializable payload and `IKernJobHandler<in TJob>` for execution inside a fresh DI scope:

```csharp
using Kern.Jobs;

public sealed record SendWelcomeEmail(string Recipient, string Name) : IKernJob;

public sealed class SendWelcomeEmailHandler : IKernJobHandler<SendWelcomeEmail>
{
    public Task HandleAsync(SendWelcomeEmail job, CancellationToken cancellationToken)
    {
        // Executed inside a fresh AsyncServiceScope per attempt.
        return Task.CompletedTask;
    }
}
```

Inject `IKernQueue` (implemented by `KernQueue`) to enqueue jobs:

```csharp
public interface IKernQueue
{
    Task<QueueEnqueueResult> DispatchAsync<TJob>(
        TJob job,
        KernDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob;

    Task<int> DispatchBulkAsync<TJob>(
        IEnumerable<TJob> jobs,
        KernDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob;
}
```

`KernDispatchOptions` supports:

| Property | Type | Description |
| --- | --- | --- |
| `Queue` | `string?` | Overrides the job's configured queue (validated against `^[a-z][a-z0-9:._-]*$`). |
| `Delay` | `TimeSpan?` | Delays availability; negative values throw `ArgumentOutOfRangeException`. |
| `DeduplicationKey` | `string?` | Prevents duplicate active jobs on the same queue (must not be blank when set). |

Payloads are serialized with `JsonNamingPolicy.CamelCase` and `JsonUnmappedMemberHandling.Disallow` (`KernJobRegistry.SerializerOptions`). Unmapped or corrupt JSON triggers a permanent failure immediately without retrying, recording `"Job payload could not be deserialized."` instead of the raw `JsonException` message so payload fragments cannot leak into dead-letter storage (Rule 14).

Core immutable records in `QueueModels.cs`: `KernJobRegistration`, `QueueEnqueueItem`, `QueueEnqueueResult(bool Enqueued, long? JobId)`, `ReservedJob`, `QueueSizes(string Queue, long Pending, long Delayed, long Reserved, long Failed)`, and `FailedJobRecord`.

## Queue Drivers (`IQueueDriver`)

`IQueueDriver` defines the backing-store contract so external brokers can plug in without changing application or worker code:

- `EnsureSchemaAsync(CancellationToken)`
- `PushAsync(QueueEnqueueItem, CancellationToken)`
- `PushBulkAsync(IReadOnlyList<QueueEnqueueItem>, CancellationToken)`
- `ReserveBatchAsync(string queue, int batchSize, TimeSpan lease, string workerId, CancellationToken)`
- `ReapExpiredLeasesAsync(CancellationToken)`
- `RenewLeaseAsync(long jobId, Guid leaseToken, TimeSpan lease, CancellationToken)`
- `AckAsync(long jobId, Guid leaseToken, CancellationToken)`
- `ReleaseAsync(long jobId, Guid leaseToken, TimeSpan delay, CancellationToken)`
- `FailAsync(long jobId, Guid leaseToken, string exceptionType, string exceptionMessage, CancellationToken)`
- `GetSizesAsync(string queue, CancellationToken)`
- `GetFailedAsync(int limit, CancellationToken)`
- `RetryFailedAsync(long? failedJobId, CancellationToken)`
- `ClearAsync(string queue, CancellationToken)`

Two drivers ship in `Kern.Jobs.Drivers`:

| Driver | Purpose | Notes |
| --- | --- | --- |
| `PostgresQueueDriver` | Production multi-node driver (`IQueueDriver`, `IAsyncDisposable`) | Takes `(string connectionString, TimeProvider timeProvider, bool useClientClock = false)`. Validates connection string with `KernPostgresValidator.Validate`, uses `NpgsqlDataSource.Create`, bulk inserts via `unnest(...)` with `ON CONFLICT ... DO NOTHING`, and retries failed jobs with `attempts = 0`, `max_attempts = GREATEST(attempts, 3)`, and `deduplication_key = NULL`. |
| `InMemoryQueueDriver` | Test & zero-config local fake (`IQueueDriver`) | Takes `(TimeProvider timeProvider)`. Synchronized with `System.Threading.Lock`, honors deduplication keys, lease tokens, reaping, and `TimeProvider` clocks. `RetryFailedAsync` requeues with original `MaxAttempts` and `deduplicationKey: null`. |

## Worker Execution (`KernQueueWorker`)

`KernQueueWorker` (`Kern.Jobs.Worker`) exposes two entry points:

- `Task<int> ProcessOnceAsync(string? queue = null, CancellationToken cancellationToken = default)` — ensures schema, reaps expired leases, claims up to `KernJobsOptions.BatchSize`, executes with `Parallel.ForEachAsync` bounded by `KernJobsOptions.MaxConcurrency`, and returns the number of claimed jobs.
- `Task RunAsync(string? queue = null, int? concurrency = null, int? batchSize = null, CancellationToken cancellationToken = default)` — ensures schema with transient retry, runs the single `ClaimLoopAsync` producer and bounded `Channel<ReservedJob>` with `workerCount` consumers, and drains/releases unread buffered jobs with `TimeSpan.Zero` on shutdown.

Runtime guarantees:

- **Lease heartbeat & fencing cancellation:** Each running job starts a `PeriodicTimer` at `KernJobsOptions.Heartbeat` calling `RenewLeaseAsync`. If renewal returns `false`, the worker flags the lease as lost, cancels the handler's `CancellationTokenSource`, and skips settlement (`AckAsync`/`ReleaseAsync`/`FailAsync`). Transient renewal errors log a warning and retry on the next tick.
- **Retry, timeout, and dead-lettering:** Unregistered job types fail permanently with `UnregisteredJobException`. `JsonException` fails permanently with a sanitized message. Host shutdown releases the job with `TimeSpan.Zero`. Exceptions (and configured `Timeout` expirations) release the job with the clamped `Backoff` delay while `job.Attempts < job.MaxAttempts`; otherwise the worker dead-letters the job with a single-line message truncated to 512 characters. Settlement calls run with a 5-second timeout.
- **Transient DB disconnect recovery:** `NpgsqlException`, `TimeoutException`, and `InvalidOperationException` in schema setup and claiming are treated as transient; the worker logs only the exception type name and retries after 250 ms. Idle polling doubles from `IdlePollMin` to `IdlePollMax` with up to 25% (capped at 100 ms) cryptographic jitter (`RandomNumberGenerator.GetInt32`).

## Node-Local `KernTick` vs. Cluster-Wide Jobs

`KernTick` (`Kern.Jobs.Ticks`) defines a repeating in-process timer executed inside **every** host process via `PeriodicTimer` and `KernTickHostedService`:

| Property | Type | Description |
| --- | --- | --- |
| `Name` | `required string` | Identifier matching `^[a-z][a-z0-9:._-]*$`, unique per host. |
| `Every` | `required TimeSpan` | Timer interval (must be `> TimeSpan.Zero`). |
| `RunOnShutdown` | `bool` | When `true`, executes once during `StopAsync`. |
| `ExecuteAsync` | `required Func<IServiceProvider, CancellationToken, Task>` | Delegate invoked inside a fresh `AsyncServiceScope` on each tick. |

Use `KernTick` only for node-local work (for example, flushing process-local metrics). Exceptions inside a tick are caught and logged by exception type name only so one failing tick cannot stop sibling ticks or the host.

For work that must execute **once across a multi-node fleet**, either:

1. Register a declarative recurring schedule with `jobs.Schedule<TJob>(...)` (recommended for cron schedules), or
2. Dispatch an ad-hoc job via `IKernQueue` with a `KernDispatchOptions.DeduplicationKey` (for instance, `$"billing-close:{periodKey}"`). PostgreSQL's unique partial index `ux_kern_jobs_dedup` enforces deduplication atomically across nodes.

## Cluster-Wide Recurring Cron Scheduler

`Kern.Jobs.Scheduling` adds a multi-node safe recurring cron scheduler backed by `IScheduleStore` (`PostgresScheduleStore` in production, `InMemoryScheduleStore` for tests and zero-config local dev):

```csharp
jobs.RegisterJob<SummarizeTasksJob, SummarizeTasksHandler>(name: "playground.summarize-tasks");
jobs.Schedule<SummarizeTasksJob>(
    name: "playground.hourly-task-summary",
    cronExpression: "0 * * * *",
    factory: static _ => new SummarizeTasksJob("scheduled"),
    timeZone: "UTC");
```

- **Multi-node coordination:** Schedule definitions and watermarks (`next_run_at`, `last_run_at`, `last_enqueued_job_id`) live in `kern_schedules` (initialized via a lock-free `to_regclass` fast-path and `pg_advisory_xact_lock(739182651)`). Each node's `KernSchedulerHostedService` polls every `KernJobsOptions.SchedulePollInterval` (default `5s`) and claims due rows atomically with `FOR UPDATE SKIP LOCKED` against PostgreSQL `now()`. Claimed slots are dispatched through `IKernQueue` with deterministic deduplication keys (`kern:schedule:<name>:<unixSeconds>`), guaranteeing at-most-once enqueueing per cron slot across any number of nodes.
- **Time zones & DST:** Standard 5-field cron expressions are evaluated with `Cronos` against `"UTC"` or any valid IANA time zone (e.g., `"America/New_York"`, `"Europe/Vienna"`).
- **Startup validation:** `KernJobsValidator.Validate` rejects invalid or impossible cron expressions, duplicate/invalid schedule names, unknown time zones, unregistered job types, null factories, invalid queue overrides, and non-positive `SchedulePollInterval` before the first request.
- **Redacted telemetry:** Dispatches emit `kern.schedule.dispatch` spans on `KernDiagnostics.JobsSource` and increment `kern.schedules.triggered` on `KernDiagnostics.JobsMeter` with schedule name, trigger kind (`scheduled`/`manual`), outcome (`enqueued`/`deduplicated`/`failed`), job type, and queue — never payloads or secrets.

## CLI Commands

`KernJobsPackage` (or `options.AddKernJobCommands()` + `options.AddKernScheduleCommands()`) registers queue and schedule `IKernCommand` implementations (`Kern.Jobs.Commands`). All flags support both `--flag value` and `--flag=value` forms; unknown options, invalid queue/schedule names, and non-positive integers are rejected with exit code `1` (Rule 11).

| Command | Flags / Arguments | Description |
| --- | --- | --- |
| `queue:work` | `[--queue <name>] [--concurrency <n>] [--batch <n>] [--once]` | Processes jobs continuously via `RunAsync`, or runs a single batch via `ProcessOnceAsync` when `--once` is passed (note `--once` uses configured `MaxConcurrency`/`BatchSize` and rejects `--once=<value>`). |
| `queue:status` | `[--queue <name>]` | Ensures schema and prints a rounded table with `Queue`, `Pending`, `Delayed`, `Reserved`, and `Failed` counts. |
| `queue:failed` | `[--limit <n>]` | Ensures schema and prints up to `n` (default `25`) dead-lettered jobs with `ID`, `Queue`, `Job`, `Attempts`, `Error`, and UTC `Failed At`. |
| `queue:retry` | `<id\|all>` | Ensures schema and requeues a single failed job ID (positive `long`) or all failed jobs (`all`, case-insensitive). Returns exit code `1` if the specified ID is not found. |
| `schedule:list` | _(none)_ | Syncs registered schedules and prints a rounded table with `Schedule`, `Cron`, `Time Zone`, `Job`, `Queue`, `Last Run`, and `Next Run`. |
| `schedule:run` | `<name>` | Manually triggers a registered schedule immediately and prints the enqueued job ID. |

```bash
dotnet run --project samples/Kern.Playground -- queue:status --queue default
dotnet run --project samples/Kern.Playground -- queue:work --queue emails --concurrency 8 --batch 16
dotnet run --project samples/Kern.Playground -- queue:work --once
dotnet run --project samples/Kern.Playground -- queue:failed --limit 50
dotnet run --project samples/Kern.Playground -- queue:retry 42
dotnet run --project samples/Kern.Playground -- queue:retry all
dotnet run --project samples/Kern.Playground -- schedule:list
dotnet run --project samples/Kern.Playground -- schedule:run playground.hourly-task-summary
```

## Testing & Resilience Expectations

Per `RULES.md`:

- **Shared driver contract (Rule 19):** Run the same behavioral test suite against both `InMemoryQueueDriver` and `PostgresQueueDriver`.
- **Bad input coverage (Rule 20):** Test blank/invalid queue and job names, negative delays/backoff, duplicate registrations, unmapped JSON fields, unknown CLI flags, and missing failed job IDs.
- **Parallel isolation (Rule 21):** Provision one database per test scope using `KernPostgresTestDatabase` and keep `UseClientClock = true` strictly inside deterministic tests.
- **Resilience gate (Rule 24):** Before calling a queue finished, verify it under:
  1. a large backlog (verifying batching, indexing, and throughput),
  2. multiple concurrent workers (verifying `FOR UPDATE SKIP LOCKED` claims execute each job once without collisions),
  3. killed workers (verifying expired leases are reaped and stale workers are fenced by `lease_token`), and
  4. a database restart (verifying `KernQueueWorker` recovers from transient `NpgsqlException` / `TimeoutException` disconnects without crashing or losing committed work).

### Soak Suite & Nightly CI

`tests/Kern.Tests/QueueSoakTests.cs`, `tests/Kern.Tests/SchedulerMailSoakTests.cs`, and `tests/Kern.Tests/RedisSoakTests.cs` (sharing `tests/Kern.Tests/SoakTestHarness.cs`, `[Trait("Category", "Soak")]`) cover Rule 24 end-to-end across queues, multi-node cron scheduling, queued `SendMailJob` retries, and optional Redis drivers:

- **Fast PR CI defaults:** `KERN_SOAK_JOB_COUNT=500` and `KERN_SOAK_WORKERS=4` keep regular PR runs quick while exercising every invariant (using `pg_terminate_backend` against the isolated test database so shared Postgres containers are never restarted).
- **Full soak runs (100k jobs + real DB restart):** Run `scripts/run-soak.sh` locally or trigger the nightly `.github/workflows/soak.yml` workflow (`cron: '0 3 * * *'` and `workflow_dispatch`):

```bash
# Default: 100,000 jobs across 8 workers against isolated kern-pg-soak (5433) and kern-redis-soak (6380)
bash scripts/run-soak.sh

# Override scale
KERN_SOAK_JOB_COUNT=50000 KERN_SOAK_WORKERS=6 bash scripts/run-soak.sh
```

| Environment Variable | Default (PR CI) | Default (`run-soak.sh`) | Purpose |
| --- | --- | --- | --- |
| `KERN_SOAK_JOB_COUNT` | `500` | `100000` | Total jobs drained in the concurrent backlog soak test. |
| `KERN_SOAK_WORKERS` | `4` | `8` | Number of concurrent `KernQueueWorker` instances. |
| `KERN_SOAK_PG_CONTAINER` | _(unset)_ | `kern-pg-soak` | When set, restarts the named dedicated PostgreSQL container mid-drain via `docker restart`. |
| `KERN_TEST_REDIS_URL` | _(optional)_ | `127.0.0.1:6380` | Enables `RedisSoakTests` (rate limiting, Pub/Sub fanout, cache, and auth session revocation). |


## Unique jobs

Jobs can enforce active-unique semantics while an identical job is pending or running (building directly on `ux_kern_jobs_dedup` and released automatically on ack, failure, or clear):

```csharp
jobs.RegisterJob<SummarizeTasksJob, SummarizeTasksHandler>(
    name: "playground.summarize-tasks",
    configure: static job =>
    {
        job.UniqueBy<SummarizeTasksJob>(static payload => payload.Reason, KernUniqueBehavior.Merge);
    });
```

- Set `job.Unique = true` to derive uniqueness from the job name and serialized JSON payload.
- Use `job.UniqueBy<TJob>(selector, onConflict)` to key uniqueness on specific fields. Keys are validated (non-blank, max 256 characters, no control characters) and stored as SHA-256 hashes (`kern:uniq:<hash>`) so sensitive identifiers are never persisted or emitted in telemetry (Rule 14).
- `KernUniqueBehavior.Reject` (default) returns `QueueEnqueueResult(Enqueued: false, JobId: null)`.
- `KernUniqueBehavior.Merge` returns `QueueEnqueueResult(Enqueued: false, JobId: existingJobId)`.
- Per-dispatch overrides are available via `KernDispatchOptions.DeduplicationKey` and `KernDispatchOptions.UniqueBehavior`.

## Overlap prevention and concurrency limits

Prevent overlapping execution or cap concurrent runs cluster-wide using `IKernLock` (register `KernLocksPackage` or another `IKernLock` implementation):

```csharp
jobs.RegisterJob<SummarizeTasksJob, SummarizeTasksHandler>(
    name: "playground.summarize-tasks",
    configure: static job =>
    {
        job.WithoutOverlapping = true; // or job.OverlapBy<SummarizeTasksJob>(j => j.TenantKey)
        // Or cap cluster-wide concurrency across all worker nodes:
        // job.MaxConcurrent = 4;
        job.OverlapLockTtl = TimeSpan.FromMinutes(2);
        job.OverlapReleaseDelay = TimeSpan.FromSeconds(5);
    });
```

- Lock names are SHA-256 hashed in telemetry (`kern.job.overlap_lock_hash`, Rule 14).
- Acquired lock leases are renewed alongside the job lease on the worker heartbeat loop and released on completion or failure.
- When a lock cannot be acquired, the job is released with `OverlapReleaseDelay` and `preserveAttempt: true` so contention never consumes `MaxAttempts`.
- If `IKernLock` is not registered, the worker fails loudly instead of falling back to single-node locking.

## Durable chains and batches

Inject `IKernJobBatches` to dispatch sequential chains or parallel batches with durable `Then`, `Catch`, and `Finally` callbacks (backed by `kern_job_batches` and `kern_job_batch_items` in PostgreSQL, or `InMemoryJobBatchStore` in tests):

```csharp
JobBatchProgress progress = await batches
    .Chain("task-summary-chain")
    .Add(new AuditTaskCreatedJob(0, "Batch summary requested"))
    .Add(new SummarizeTasksJob("batch"))
    .Then(new AuditTaskCreatedJob(0, "Batch summary completed"))
    .Catch(new AuditTaskCreatedJob(0, "Batch summary failed"))
    .Finally(new AuditTaskCreatedJob(0, "Batch summary finished"))
    .DispatchAsync(cancellationToken);
```

- Use `batches.Batch(name)` for parallel fan-out or `batches.Chain(name)` for strict sequential execution.
- Call `.AllowFailures()` to continue dispatching remaining chain items and finish in-flight batch items after a failure (`Catch` runs once on first failure; `Finally` runs once all items settle).
- `Then`/`Catch` and `Finally` callbacks are enqueued as independent durable jobs once the batch settles and may execute concurrently across workers.
- Inspect progress via `batches.GetProgressAsync(batchId)` or `kern queue:batch [<id>] [--limit N]`, list summaries via `batches.ListAsync(...)`, and cancel pending work via `batches.CancelAsync(batchId)`.

## Managing failed jobs

- `kern queue:failed [--limit N]` — lists failed job metadata with exception messages redacted via `KernJobRedactor` and without printing payloads.
- `kern queue:retry <id|--all>` — requeues one failed job by ID or all failed jobs (also accepts `all`).
- `kern queue:forget <id|--all>` — permanently deletes one failed job by ID or all failed jobs (also accepts `all`).
- `kern queue:batch [<id>] [--limit N]` — inspects durable batches and chains without exposing payloads.
