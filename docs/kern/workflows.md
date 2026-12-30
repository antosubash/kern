# Durable Multi-Node Workflows

`Kern.Jobs.Workflows` adds durable, multi-day replay-journaled workflows on top of `Kern.Jobs`. Workflows advance on the same `KernQueueWorker` workers as regular background jobs via an internal `WorkflowAdvanceJob` (reserved job name `"kern.workflow.advance"`), storing durable run state, step outputs, and wait tokens in PostgreSQL (`PostgresWorkflowStore`) or in memory (`InMemoryWorkflowStore`) for tests and zero-config local development.

## Overview

Each workflow invocation is persisted as a run (`kern_workflow_runs`) with an append-only step journal (`kern_workflow_steps`) and optional external wait tokens (`kern_workflow_tokens`):

- **Shared worker pool:** `AddKernJobs` registers `WorkflowAdvanceJob` and its scoped `WorkflowAdvanceJobHandler` automatically under the reserved name `"kern.workflow.advance"`. User jobs cannot register that name (`KernJobsValidator` rejects it at startup).
- **Replay-based durability:** Every time a run wakes from a sleep, receives an external token, or retries after a failure, a worker acquires a fenced run lease and re-executes the handler from the top. Completed steps return immediately from the journal without re-running side effects.
- **No long-lived worker threads:** Sleeping or waiting for days holds zero worker threads or database connections. Suspension clears the lease and schedules a delayed `WorkflowAdvanceJob` (or leaves wake-up to token resolution).

## Wiring in `Bootstrap/AppOptions.cs`

Register workflows inside `AddKernJobs` with `RegisterWorkflow<TWorkflow, THandler>`, and register the CLI commands with `options.AddKernWorkflowCommands()`:

```csharp
using Kern.Core;
using Kern.Jobs;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    ConfigureServices = services =>
    {
        services.AddKernJobs(jobs =>
        {
            jobs.PostgresConnectionString = databaseUrl;
            jobs.RegisterWorkflow<TaskApprovalWorkflow, TaskApprovalWorkflowHandler>(
                name: "tasks.approval",
                configure: workflow =>
                {
                    workflow.Queue = "default";
                    workflow.MaxAttempts = 3;
                    workflow.Lease = TimeSpan.FromSeconds(60);
                    workflow.Backoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];
                });
        });
    },
};

options.AddKernJobCommands();
options.AddKernWorkflowCommands();
```

`AddKernJobs` wires `KernWorkflowRegistry`, `IKernWorkflowEngine` (`KernWorkflowEngine`), and `IWorkflowStore` (`PostgresWorkflowStore` when `PostgresConnectionString` is set, otherwise `InMemoryWorkflowStore`) as singletons, and registers each `IKernWorkflowHandler<TWorkflow>` as scoped.

When `name` is omitted in `RegisterWorkflow<TWorkflow, THandler>`, it defaults to `(typeof(TWorkflow).FullName ?? typeof(TWorkflow).Name).ToLowerInvariant()`. The workflow's `Queue` is initialized to `KernJobsOptions.DefaultQueue` before `configure` runs.

### `KernWorkflowOptions`

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `Queue` | `string` | `"default"` | Target queue for `WorkflowAdvanceJob` dispatches (initialized from `KernJobsOptions.DefaultQueue`). |
| `MaxAttempts` | `int` | `3` | Maximum execution failures before the run moves to `Failed`. |
| `Lease` | `TimeSpan` | `60s` (`TimeSpan.FromSeconds(60)`) | Run lease duration. Effective lease is `min(workflow.Lease, jobs.Lease)`. |
| `Backoff` | `IReadOnlyList<TimeSpan>` | `[5s, 30s, 2m]` | Per-failure retry delay schedule; clamped to the last element. Empty means `TimeSpan.Zero`. |

`KernJobsValidator.Validate` collects all startup problems into one `KernStartupException`: workflow names and queues must match `^[a-z][a-z0-9:._-]*$`, names and `WorkflowType` entries must be unique, `MaxAttempts > 0`, `Lease > TimeSpan.Zero`, and `Backoff` entries must be non-negative.

## Writing Workflow Handlers

Implement the marker interface `IKernWorkflow` for the serializable input record and `IKernWorkflowHandler<in TWorkflow>` for the handler:

```csharp
using Kern.Jobs.Workflows;

public sealed record TaskApprovalWorkflow(int TaskId, string Title) : IKernWorkflow;

public sealed class TaskApprovalWorkflowHandler : IKernWorkflowHandler<TaskApprovalWorkflow>
{
    public async Task ExecuteAsync(
        WorkflowRun run,
        TaskApprovalWorkflow workflow,
        CancellationToken cancellationToken)
    {
        await run.DoAsync(
            "notify.requester",
            ct => SendNotificationAsync(workflow.TaskId, ct),
            cancellationToken);

        string reviewer = await run.StepAsync(
            "assign.reviewer",
            ct => PickReviewerAsync(workflow.TaskId, ct),
            cancellationToken);

        await run.SleepAsync("cooldown", TimeSpan.FromMinutes(15), cancellationToken);

        ApprovalDecision decision = await run.WaitForAsync<ApprovalDecision>(
            "await.approval",
            new WorkflowWaitOptions
            {
                Timeout = TimeSpan.FromDays(3),
                OnTokenCreated = (tokenId, ct) => PersistTokenReferenceAsync(workflow.TaskId, tokenId, ct),
            },
            cancellationToken);

        await run.DoAsync(
            "apply.decision",
            ct => ApplyDecisionAsync(workflow.TaskId, reviewer, decision, ct),
            cancellationToken);
    }
}
```

### `WorkflowRun` API

`WorkflowRun` exposes `RunId` (`Guid`), `Version` (`int`), and `StoreNow` (`DateTimeOffset`, the authoritative store clock at lease acquisition). Step names must match `^[a-z][a-z0-9:._-]*$`.

| Method | Kind | Behavior |
| --- | --- | --- |
| `DoAsync(stepName, action, ct)` | `"do"` | Runs a side effect once and records completion without output JSON. Skips on replay. |
| `StepAsync<TResult>(stepName, action, ct)` | `"step"` | Runs `action`, persists serialized JSON output, and returns the cached value on replay. |
| `SleepAsync(stepName, duration, ct)` | `"sleep"` | Suspends for a non-negative relative `TimeSpan`. `TimeSpan.Zero` records immediately without suspending. |
| `SleepUntilAsync(stepName, wakeAt, ct)` | `"sleep"` | Suspends until a UTC `DateTimeOffset`. Times `<= StoreNow` record immediately without suspending. |
| `WaitForAsync<TPayload>(stepName, options, ct)` | `"wait"` | Creates a pending token, suspends the run until resolved or timed out, and returns the resolved `TPayload`. |

`WorkflowWaitOptions` configures wait steps:

| Property | Type | Description |
| --- | --- | --- |
| `Timeout` | `TimeSpan?` | Optional relative timeout (must be `> TimeSpan.Zero`). Schedules a delayed `WorkflowAdvanceJob` with dedup key `wf-timeout:{runId:N}:{sequence}`. |
| `TokenId` | `string?` | Optional caller-supplied token ID matching `^[a-zA-Z0-9._-]{16,128}$`. Defaults to 32 lowercase hex characters from `RandomNumberGenerator.GetHexString(32, lowercase: true)`. |
| `OnTokenCreated` | `Func<string, CancellationToken, Task>?` | Async callback invoked after the wait state commits so you can store or send the token ID. |

## Determinism & Replay Rules

Because handlers re-execute from the beginning on every wake-up or retry, step sequence and identity must stay deterministic for a given run:

- **Journal checks (`WorkflowReplayException`):** At each sequence index, `WorkflowRun` verifies that both `step_kind` and `step_key` match the recorded row. Any mismatch throws `WorkflowReplayException` and **fails the run permanently without retrying**.
- **Keep side effects inside `DoAsync` / `StepAsync`:** Never call external APIs, read `DateTimeOffset.UtcNow`, generate random values, or branch on mutable external state directly in the handler body outside a step. Use `run.StoreNow` for deterministic time comparisons when needed.
- **Do not swallow internal control-flow exceptions:** `WorkflowRun` signals suspension and lease loss using internal exceptions (`WorkflowSuspendedException` and `WorkflowLeaseLostException`) caught by `WorkflowAdvanceJobHandler`. Because those types are internal, a broad `catch (Exception)` around any `WorkflowRun` call will swallow them and break suspension or fencing. Catch only specific expected exceptions (for example, `WorkflowTokenTimeoutException`).
- **Evolving deployed workflows:** Changing step order, names, or kinds in code for in-flight runs causes `WorkflowReplayException`. Keep existing steps stable or register a new workflow name for incompatible versions.

## Starting Runs, External Events & Timeouts

Inject `IKernWorkflowEngine` (`KernWorkflowEngine`) to manage runs and deliver external signals:

```csharp
WorkflowStartResult started = await engine.StartAsync(
    new TaskApprovalWorkflow(task.Id, task.Title),
    new WorkflowStartOptions { DeduplicationKey = $"task-approval:{task.Id}" },
    cancellationToken);

WorkflowTokenResolveResult resolved = await engine.ResolveTokenAsync(
    tokenId,
    new ApprovalDecision(Approved: true, Note: "Looks good"),
    cancellationToken);
```

- `StartAsync<TWorkflow>` assigns a `Guid.CreateVersion7()` run ID, persists the run, and dispatches `WorkflowAdvanceJob` with deduplication key `wf-start:{runId:N}`. Duplicate `(workflow_name, deduplication_key)` calls return `Created: false` with the existing `RunId`.
- `ResolveTokenAsync<TPayload>` validates `tokenId` against `^[a-zA-Z0-9._-]{16,128}$`, commits the payload atomically, and dispatches `WorkflowAdvanceJob` with deduplication key `wf-token:{tokenId}`.
- `CancelAsync(runId)` cancels any non-terminal run and marks its `'pending'` tokens `'cancelled'`.
- `GetDetailsAsync(runId)` returns `WorkflowRunDetails` (`Run`, `Steps`, `Tokens`) or `null`.
- `ListRunsAsync(status, limit)` returns summaries ordered by `(updated_at DESC, id DESC)`; `limit` defaults to `20` and must be between `1` and `500`.

### Handling Wait Timeouts

When a wait token's `expires_at <= StoreNow` (or its status is already `'expired'`), `WaitForAsync<TPayload>` marks it expired and throws `WorkflowTokenTimeoutException`.

- **Compensation pattern:** Catch `WorkflowTokenTimeoutException` specifically around `WaitForAsync<TPayload>` to execute deterministic fallback steps (for example, escalating or auto-closing a task) and finish the run cleanly.
- **Uncaught timeout:** Leaving `WorkflowTokenTimeoutException` uncaught treats it as a handler failure — it increments `failure_count` and retries according to `MaxAttempts` and `Backoff` before moving the run to `Failed`.

## Multi-Node Coordination & PostgreSQL Schema

`PostgresWorkflowStore` follows the same stateless multi-node design as `PostgresQueueDriver`:

- **Advisory-locked DDL:** `PostgresWorkflowSchema.EnsureAsync` guards schema creation with `SELECT pg_advisory_xact_lock(739182646);` (separate from the queue lock `739182645`) so concurrent nodes cannot race on startup.
- **Fenced run leases:** `TryAcquireRunLeaseAsync` assigns a fresh `lease_token` via PostgreSQL `gen_random_uuid()` and increments `version`. Every mutation (`RenewRunLeaseAsync`, `AppendStepAsync`, `SuspendForSleepAsync`, `SuspendForWaitAsync`, `MarkTokenExpiredAsync`, `CompleteRunAsync`, `FailRunPermanentlyAsync`, `RecordFailureOrRetryAsync`) requires `WHERE id = @runId AND lease_token = @leaseToken AND status = 'running'`. A background `PeriodicTimer` renews the lease at `effectiveLease / 3` (clamped down when `< 50ms`) and cancels execution if renewal returns `false`.
- **Atomic token resolution:** `ResolveTokenAsync` runs inside a transaction with `SELECT ... FROM kern_workflow_tokens t JOIN kern_workflow_runs r ON r.id = t.run_id WHERE t.token_id = @tokenId FOR UPDATE;`. It rejects missing tokens, finished runs, non-pending tokens, and tokens where `expires_at <= now()`, marking expired tokens in-place before returning. On success, it updates the token to `'resolved'` and wakes a `'waiting'` run back to `'pending'` atomically.
- **Authoritative database clock:** All timestamps (`created_at`, `updated_at`, `completed_at`, `lease_until`, `wake_at`, `expires_at`, `resolved_at`) use PostgreSQL `now()` and `make_interval(secs => ...)` so host clock skew across nodes cannot expire leases or tokens early.
- **HOT/autovacuum tuning:** `kern_workflow_runs` sets `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, and `autovacuum_analyze_scale_factor = 0.01` to keep tuple updates in-place and bloat low.
- **Queue contention & wake-up deduplication:** Wake-up dispatches use deterministic queue deduplication keys: `wf-start:{runId:N}`, `wf-sleep:{runId:N}:{sequence}`, `wf-timeout:{runId:N}:{sequence}`, `wf-token:{tokenId}`, `wf-contend:{runId:N}` (250 ms delay if another worker still holds the lease), and `wf-retry:{runId:N}:{failureCount}`.

### Tables & Indexes

| Table | Key & Constraints | Indexes |
| --- | --- | --- |
| `kern_workflow_runs` | `id uuid PRIMARY KEY`, `status CHECK ('pending','running','sleeping','waiting','completed','failed','cancelled')`, `version >= 0`, `failure_count >= 0`, `max_attempts > 0` | `ux_kern_workflow_runs_dedup` unique partial on `(workflow_name, deduplication_key) WHERE deduplication_key IS NOT NULL`; `ix_kern_workflow_runs_status_updated` on `(status, updated_at DESC)` |
| `kern_workflow_steps` | `PRIMARY KEY (run_id, sequence)`, FK `run_id` `ON DELETE CASCADE`, `sequence >= 0`, `step_kind CHECK ('do','step','sleep','wait')` | Primary key |
| `kern_workflow_tokens` | `token_id text PRIMARY KEY`, FK `run_id` `ON DELETE CASCADE`, `sequence >= 0`, `status CHECK ('pending','resolved','expired','cancelled')` | `ux_kern_workflow_tokens_run_seq` unique on `(run_id, sequence)`; `ix_kern_workflow_tokens_run` on `(run_id)` |

## Payload & Secret Hygiene

Workflow inputs, step outputs, and token payloads are stored as `jsonb` strictly for replay and deserialized with `JsonNamingPolicy.CamelCase` and `JsonUnmappedMemberHandling.Disallow` (`KernWorkflowRegistry.SerializerOptions`):

- **Summary, list, and CLI omit payloads:** `WorkflowRunSummary` and `ListRuns` never query `input`, `output`, or `payload`. `workflow:list` and `workflow:status` display metadata only (IDs, names, status, queue, version, step keys/kinds, token IDs/statuses, and UTC timestamps) — never raw inputs, step outputs, or token payloads.
- **Scrubbed JSON errors:** Any `JsonException` during input, step output, or token payload deserialization fails the run permanently with the fixed message `"Workflow input or step payload could not be deserialized."` instead of the raw `JsonException.Message`, preventing payload fragments from leaking into `failure_message` (Rule 14).
- **Sanitized failure messages & logs:** Other failure messages are normalized to a single line and truncated to 512 characters. Transient DB errors during heartbeat/settlement log only the exception type name.
- Do not store raw secrets, passwords, or session tokens in workflow inputs, step outputs, or token payloads; store short-lived references or opaque IDs instead.

## Testing

Use the in-memory store for fast unit/replay tests and `KernPostgresTestDatabase` for contract and multi-node tests:

- **`InMemoryWorkflowStore` + `FakeTimeProvider`:** Leaving `PostgresConnectionString` as `null` wires both `InMemoryQueueDriver` and `InMemoryWorkflowStore` against the injected `TimeProvider`. Advance `FakeTimeProvider` to test `SleepAsync`, `SleepUntilAsync`, and `WaitForAsync` timeouts without wall-clock delays.
- **Deterministic PostgreSQL tests:** Set `KernJobsOptions.UseClientClock = true` strictly inside tests so `PostgresWorkflowStore` and `PostgresQueueDriver` substitute the injected `TimeProvider` instead of PostgreSQL `now()`. Keep it `false` (default) in production.
- **Shared contract tests:** Run the same behavioral contract suite against both `InMemoryWorkflowStore` and `PostgresWorkflowStore` (Rule 19).

### Core DTO Properties

| Type | Properties |
| --- | --- |
| `WorkflowRunSummary` | `RunId` (`Guid`), `WorkflowName` (`string`), `Queue` (`string`), `Status` (`WorkflowStatus`), `Version` (`int`), `CreatedAt` (`DateTimeOffset`), `UpdatedAt` (`DateTimeOffset`), `WakeAt` (`DateTimeOffset?`), `CompletedAt` (`DateTimeOffset?`), `FailureType` (`string?`), `FailureMessage` (`string?`) |
| `WorkflowStepRecord` | `RunId` (`Guid`), `Sequence` (`int`), `StepKey` (`string`), `StepKind` (`string`), `OutputJson` (`string?`), `CompletedAt` (`DateTimeOffset`) |
| `WorkflowTokenRecord` | `TokenId` (`string`), `RunId` (`Guid`), `Sequence` (`int`), `StepKey` (`string`), `Status` (`string`), `PayloadJson` (`string?`), `ExpiresAt` (`DateTimeOffset?`), `CreatedAt` (`DateTimeOffset`), `ResolvedAt` (`DateTimeOffset?`) |
| `WorkflowTokenResolveResult` | `Resolved` (`bool`), `RunId` (`Guid?`), `FailureReason` (`string?`) |

## CLI Commands

Registering `KernJobsPackage` automatically installs both queue commands (`queue:work`, `queue:status`, `queue:failed`, `queue:retry`) and workflow commands (`workflow:list`, `workflow:status`, `workflow:cancel`). For manual wiring without `options.Packages`, call `options.AddKernWorkflowCommands()` to register the three workflow `IKernCommand` commands (`Kern.Jobs.Commands`). Unknown options, invalid statuses, out-of-range limits, and empty/invalid GUIDs return exit code `1`. Options accept both `--flag value` and `--flag=value`.

| Command | Arguments / Flags | Description |
| --- | --- | --- |
| `workflow:list` | `[--status <status>] [--limit <n>]` | Lists runs ordered by most recently updated. `status` matches `WorkflowStatus` names case-insensitively (numeric values rejected). `limit` defaults to `25` (range `1`–`500`). |
| `workflow:status` | `<run-id>` | Prints rounded tables for the run summary, recorded steps (`Seq`, `Kind`, `Key`, `Completed`), and wait tokens (`Token ID`, `Step`, `Status`, `Expires`, `Resolved`). |
| `workflow:cancel` | `<run-id>` | Cancels a non-terminal run and its pending wait tokens. Exits `1` if missing or already terminal. |

```bash
dotnet run --project samples/Kern.Playground -- workflow:list --status waiting --limit 10
dotnet run --project samples/Kern.Playground -- workflow:status 0195f3c8-7a2b-7c10-9a4e-8f1d2c3b4a5e
dotnet run --project samples/Kern.Playground -- workflow:cancel 0195f3c8-7a2b-7c10-9a4e-8f1d2c3b4a5e
```

## Playground Example (`TaskApprovalWorkflow`)

`samples/Kern.Playground` includes a three-step `TaskApprovalWorkflow` wired with inspection and approval endpoints:

| Endpoint | Purpose |
| --- | --- |
| `POST /api/tasks/{id}/approval` | Starts a `TaskApprovalWorkflow` run for the given task. |
| `GET /api/workflows/{runId}` | Returns the workflow run summary, steps, and wait token metadata (`GetDetailsAsync`). |
| `POST /api/workflows/tokens/{tokenId}` | Resolves a pending approval wait token (`ResolveTokenAsync`) to wake and finish the run. |
