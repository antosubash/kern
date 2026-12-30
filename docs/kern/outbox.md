# Transactional Outbox

Kern provides a multi-node transactional outbox in `Kern.Data.Outbox` so background jobs, transactional emails, and realtime broadcasts commit atomically with the caller's PostgreSQL EF Core transaction.

If a database write rolls back, zero outbox rows persist and zero side effects fire. If a process crashes after commit before relaying, any surviving node's `KernOutboxRelayService` reclaims the expired lease and delivers the side effects with at-least-once semantics and deduplication.

## Setup

Register `KernOutboxPackage` in `Bootstrap/AppOptions.cs`:

```csharp
options.Packages.Add(new KernOutboxPackage(outbox =>
{
    if (usePostgres)
    {
        outbox.PostgresConnectionString = databaseUrl;
    }
}));
```

Installing `KernJobsPackage`, `KernMailPackage`, or `KernRealtimePackage` automatically registers the matching `IOutboxHandler`:

| Kind | Package | Adapter | Relay target |
| --- | --- | --- | --- |
| `job` | `Kern.Jobs` | `JobOutboxHandler` | `IQueueDriver.PushAsync` (dedup key `outbox:{id}` when omitted) |
| `mail` | `Kern.Mail` | `MailOutboxHandler` | `IKernMailer.SendAsync` (`SendMailJob` with dedup key `outbox:{id}` when omitted) |
| `realtime` | `Kern.Realtime` | `RealtimeOutboxHandler` | `IKernBroadcaster.BroadcastAsync` / `InvalidateAsync` |

## Usage inside an EF Core transaction

`AddKernPostgres` enables `NpgsqlRetryingExecutionStrategy`, so wrap user-initiated transactions in `CreateExecutionStrategy().ExecuteAsync(...)`:

```csharp
IExecutionStrategy strategy = db.Database.CreateExecutionStrategy();
await strategy.ExecuteAsync(async token =>
{
    await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);

    db.Tasks.Add(entity);
    await db.SaveChangesAsync(token);

    await outbox.EnqueueJobAsync(new AuditTaskCreatedJob(entity.Id, entity.Title), registry, jobsOptions, db, dedupKey: $"task:{entity.Id}:job", cancellationToken: token);
    await outbox.SendMailTemplateAsync<TaskCreatedEmail>(mailTemplate, renderer, mailOptions, db, parameters, dedupKey: $"task:{entity.Id}:mail", cancellationToken: token);
    await outbox.InvalidateAsync("tasks", db, dedupKey: $"task:{entity.Id}:realtime", cancellationToken: token);

    await tx.CommitAsync(token);
}, ct);
```

After commit, call `await relay.RelayBatchAsync(ct)` inside a best-effort handler for low-latency delivery, or let the background `KernOutboxRelayService` poll on `PollInterval`.

For PostgreSQL queue-only writes without an outbox hop, `PostgresQueueDriver.PushAsync(QueueEnqueueItem item, DbTransaction? transaction, CancellationToken cancellationToken)` also supports direct transaction enlistment.

## Postgres, Redis, and external driver semantics

- The outbox table (`kern_outbox_messages`, advisory lock `739182652`) always lives in PostgreSQL alongside the business write so commit/rollback is strictly ACID.
- When using external drivers such as `Kern.Redis` for realtime broadcasts (or SMTP/HTTP APIs for mail), those external systems cannot participate in a PostgreSQL transaction. The outbox commits the intent inside PostgreSQL, and `KernOutboxRelayService` relays the committed row to the configured `IKernBroadcaster`, `IMailTransport`, or `IQueueDriver`.
- Delivery is **at-least-once**: workers claim rows with `FOR UPDATE SKIP LOCKED`, fence mutations with `lease_token`, and use the authoritative PostgreSQL clock (`now()`) by default (`UseClientClock` is for deterministic tests only).
- `ux_kern_outbox_dedup` (`WHERE dedup_key IS NOT NULL`) prevents duplicate staging for the lifetime of the row, including dispatched rows until `PruneDispatchedAsync` removes rows older than `PruneDispatchedAfter` (default 7 days).

## CLI commands

| Command | Description |
| --- | --- |
| `outbox:status` | Prints redacted aggregate counts (`Pending`, `Delayed`, `Reserved`, `Dispatched`, `Dead-Lettered`). |
| `outbox:relay [--once]` | Runs a single relay batch (`--once`) or continuously relays committed messages until canceled. |

## Security and observability

- Validation errors, structured logs, OpenTelemetry traces (`Kern.Outbox`), metrics (`kern.outbox.messages.relayed`), and CLI commands never emit raw payloads, deduplication keys, exception messages, or connection strings.
- Only `kern.outbox.kind` and `kern.outbox.outcome` are attached as span and metric tags.
