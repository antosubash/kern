# Multi-Node Audit Trail (`Kern.Core.Audit` & `Kern.Data.Audit`)

Kern provides a structured, append-only, Rule 14-safe audit trail for recording security- and business-relevant mutations across stateless web nodes, background workers, and CLI commands.

## Registration (`Bootstrap/AppOptions.cs`)

Register `KernAuditPackage` alongside your other subsystem packages:

```csharp
using Kern.Data.Audit;
using Kern.Jobs.Audit;

options.Packages.Add(new KernAuditPackage(audit =>
{
    if (usePostgres)
    {
        audit.PostgresConnectionString = databaseConnectionString;
    }

    audit.RetentionPeriod = TimeSpan.FromDays(90);
}));

// Optional: schedule recurring retention cleanup via Kern.Jobs
options.Packages.Add(new KernJobsPackage(jobs =>
{
    jobs.ScheduleAuditPrune(cronExpression: "30 2 * * *", timeZone: "UTC");
}));
```

When `PostgresConnectionString` is configured, events are stored in PostgreSQL (`kern_audit_events`, provisioned via lock-free `to_regclass` fast-path + advisory lock `739182663`, using authoritative DB `now()`). When omitted, `InMemoryAuditStore` is used for zero-config local development and unit tests.

## Recording Events (`IKernAuditLog`)

```csharp
await auditLog.RecordAsync(
    new AuditEventInput
    {
        Action = "task.created",
        ActorType = AuditActorType.User,
        ActorId = userId,           // SHA-256 hashed before persistence (Rule 14)
        ResourceType = "task",
        ResourceId = task.Id.ToString(CultureInfo.InvariantCulture), // SHA-256 hashed
        Outcome = AuditOutcome.Success,
        Metadata = new Dictionary<string, string>
        {
            ["done"] = "false",
        },
    },
    cancellationToken);
```

### Rule 14 Secret & PII Hygiene

- `ActorId` and `ResourceId` are **always SHA-256 hashed** (`ActorIdHash`, `ResourceIdHash`) before reaching `IAuditStore`.
- `KernAuditRedactor` rejects forbidden metadata keys (`password`, `secret`, `token`, `api_key`, `authorization`, `cookie`, `email`, `phone`, `ssn`, `session`, `jwt`, `connection_string`, `totp`, `recovery_code`, etc.), control characters, oversized values, and invalid action identifiers.
- OpenTelemetry spans (`KernDiagnostics.AuditSource`) and metrics (`kern.audit.events`) emit only `kern.audit.action` and `kern.audit.outcome`.

## Opt-In EF Core Allowlist Interceptor

Annotate entities with `[KernAuditable("resource")]` and explicitly mark only non-secret properties with `[KernAuditedProperty]`:

```csharp
[KernAuditable("task")]
public sealed class TaskEntity
{
    public int Id { get; set; }

    [KernAuditedProperty]
    public bool Done { get; set; }
}
```

Attach `KernAuditSaveChangesInterceptor` (registered scoped by `AddKernAudit`) to your `DbContextOptionsBuilder` via `AddInterceptors(...)`. Unannotated entities and properties are ignored, and failed saves never emit audit events.

## CLI Commands & Ops Dashboard

- `audit:list [--action <action>] [--outcome <success|denied|failure>] [--limit <1-500>]` — displays recent redacted events with shortened SHA-256 hashes.
- `audit:prune [--older-than <Nd|Nh|Nm>] --force` — prunes events older than the retention window (refuses destructive deletion without `--force`).
- `Kern.Contrib.Admin` (in [`antosubash/kern-contrib`](https://github.com/antosubash/kern-contrib)) automatically renders a read-only redacted **Audit trail** section with 24-hour counts and recent events when `IKernAuditLog` is registered.
