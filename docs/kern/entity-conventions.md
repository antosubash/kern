# EF Core Entity Conventions (`Kern.Data.Conventions`)

Kern provides opt-in compile-time entity interfaces for the three most common PostgreSQL / EF Core persistence patterns — with zero boilerplate and zero extra packages:

1. **`ITimestampedEntity`** (`CreatedAt`, `UpdatedAt`): Maintained automatically via the injected `TimeProvider` (never `DateTime.UtcNow`). `CreatedAt` is protected from accidental modification on updates.
2. **`ISoftDeletable`** (`DeletedAt`): `DbContext.Remove(entity)` sets `DeletedAt` instead of issuing a SQL `DELETE`, and `modelBuilder.ApplyKernConventions()` adds a global query filter `e => e.DeletedAt == null`. Use `dbContext.ForceRemove(entity)` for permanent deletion and `dbContext.Restore(entity)` to restore.
3. **`IConcurrencyEntity`** (`uint RowVersion`): Mapped by `modelBuilder.ApplyKernConventions()` to PostgreSQL's native `xmin` system column (`IsRowVersion()`) — zero extra migration columns — and paired with `.HandleConcurrencyConflicts("resource")` to translate `DbUpdateConcurrencyException` into Rule 16 `409 Conflict` (`KernConflictProblem`).

## Wiring

`AddKernPostgres<TContext>` registers `KernEntityConventionsInterceptor` automatically (`EnableEntityConventions = true` by default). Call `modelBuilder.ApplyKernConventions()` inside `OnModelCreating`:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    // ... entity configuration ...
    modelBuilder.ApplyKernConventions();
}
```

Protect write endpoints with `.HandleConcurrencyConflicts(...)`:

```csharp
routes.MapPatch("/tasks/{id:int}", handler)
    .HandleConcurrencyConflicts("task");
```
