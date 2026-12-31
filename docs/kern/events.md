# Domain Events & Queued Listeners

Kern provides a strongly-typed, explicit domain event bus (`Kern.Core.Events`) with queued listeners (`Kern.Jobs.Events`), transactional outbox staging (`Kern.Data.Events`), CLI inspection (`event:list`), OpenTelemetry diagnostics (`Kern.Events`), and scoped test assertions (`KernTestApp.Events`).

## Defining events & listeners

An event is a plain `record` or `class` implementing `IKernEvent`. A listener implements `IKernEventListener<TEvent>` and receives scoped DI services through its constructor:

```csharp
using Kern.Core.Events;

public sealed record OrderPlacedEvent(Guid OrderId, string CustomerEmail, long TotalCents) : IKernEvent;

public sealed class InvalidateOrderStatsListener : IKernEventListener<OrderPlacedEvent>
{
    private readonly HybridCache _cache;

    public InvalidateOrderStatsListener(HybridCache cache) => _cache = cache;

    public Task HandleAsync(OrderPlacedEvent @event, CancellationToken cancellationToken) =>
        _cache.RemoveAsync("orders:stats", cancellationToken).AsTask();
}
```

### Polymorphic / interface listeners

Listeners can bind to any interface or base type implementing `IKernEvent`:

```csharp
public interface IAuditableEvent : IKernEvent
{
    string AuditSummary { get; }
}
```

Registering `events.Listen<IAuditableEvent, RecordAuditListener>()` matches every concrete event implementing `IAuditableEvent`. Resolution is cached per concrete event type with zero assembly scanning.

## Registration

Install `KernEventsPackage` in `Bootstrap/AppOptions.cs`:

```csharp
options.Packages.Add(new KernEventsPackage(static events =>
{
    events.Listen<OrderPlacedEvent, InvalidateOrderStatsListener>();
    events.ListenAtDispatch<OrderPlacedEvent, ReserveStockListener>();
    events.ListenQueued<OrderPlacedEvent, SendOrderReceiptJob>(
        map: static e => new SendOrderReceiptJob(e.OrderId, e.CustomerEmail),
        configure: static d => d.Queue = "emails",
        shouldQueue: static e => e.TotalCents > 0);
}));
```

### Cross-package registration

Any `IKernPackage` can contribute listeners via `app.Events(...)` (package listeners run before application listeners):

```csharp
public void Register(KernPackageRegistrar app)
{
    app.Events(static events => events.Listen<UserRegisteredEvent, SendWelcomeBonusListener>());

    // Or register both the background job and its queued event listener in one call:
    app.ListenQueued<OrderPlacedEvent, SendOrderReceiptJob, SendOrderReceiptJobHandler>(
        map: static e => new SendOrderReceiptJob(e.OrderId, e.CustomerEmail));
}
```

## Dispatching events

### Direct dispatch (`IKernEventDispatcher`)

```csharp
await events.DispatchAsync(new OrderPlacedEvent(order.Id, email, total), cancellationToken);
```

- Listeners execute sequentially in deterministic order (package listeners first, then application listeners).
- Direct dispatch fails fast on the first listener exception.
- Use `events.HasListeners<TEvent>()` to skip expensive payload preparation when no listeners are registered.

### Transactional dispatch (`IKernTransactionalEventDispatcher`)

When dispatching inside an active EF Core transaction, inject `IKernTransactionalEventDispatcher` and call `DispatchInTransactionAsync`:

```csharp
await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);

db.Orders.Add(order);
await db.SaveChangesAsync(ct);

await transactionalEvents.DispatchInTransactionAsync(
    new OrderPlacedEvent(order.Id, email, total),
    db,
    dedupKeyPrefix: $"order:{order.Id}",
    cancellationToken: ct);

await tx.CommitAsync(ct);
```

1. **`AtDispatch` listeners** run immediately inside the active transaction so their database writes commit or roll back atomically with the caller.
2. **Queued listeners** are staged atomically into `kern_outbox_messages` via `IKernOutbox` (when `KernOutboxPackage` is installed), guaranteeing zero lost jobs on a post-commit crash and zero phantom jobs on rollback.
3. **`Sync` listeners** are buffered on the transaction by `KernTransactionEventsInterceptor` and run only after `CommitAsync` succeeds (discarded on rollback or failure).

## CLI commands & generators

| Command | Purpose |
| --- | --- |
| `event:list [--event <filter>] [--json]` | Lists every registered listener in execution order with its mode (`sync`, `at-dispatch`, `queued`), queue, and source (`package` / `app`). |
| `kern make:event <Name>` | Scaffolds an `IKernEvent` record under `Events/`. |
| `kern make:listener <Name>` | Scaffolds an `IKernEventListener<TEvent>` under `Listeners/`. |

## Testing (`Kern.Testing`)

`KernTestApp<TEntryPoint>.Events` automatically records every dispatched event while allowing real listeners to run by default. To suppress listeners selectively:

```csharp
app.Events.Fake(); // Suppress all listeners
app.Events.FakeOnly(typeof(OrderPlacedEvent)); // Suppress only selected events
app.Events.FakeExcept(typeof(OrderShippedEvent)); // Suppress all except selected events
app.Events.Clear(); // Clear setup events

app.Events.AssertDispatched<OrderPlacedEvent>(e => e.TotalCents == 2500);
app.Events.AssertDispatchedTimes<OrderPlacedEvent>(1);
app.Events.AssertNotDispatched<OrderCancelledEvent>();
```

## Observability & redaction

`KernEventDispatcher` emits spans on `KernDiagnostics.EventsSource` (`Kern.Events`) and increments `kern.events.dispatched` on `KernDiagnostics.EventsMeter` using only redacted type and mode tags (`kern.event.type`, `kern.event.listener`, `kern.event.mode`, `kern.event.outcome`). Event payloads and exception messages are never logged or tagged (Rule 14).
