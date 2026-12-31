using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Kern.Data.Conventions;

/// <summary>
/// Stateless <see cref="SaveChangesInterceptor"/> that maintains <see cref="ITimestampedEntity"/> timestamps
/// via the injected <see cref="TimeProvider"/> and converts <see cref="ISoftDeletable"/> removals into
/// soft-delete updates unless explicitly force-deleted.
/// </summary>
public sealed class KernEntityConventionsInterceptor : SaveChangesInterceptor
{
    private readonly TimeProvider _timeProvider;

    public KernEntityConventionsInterceptor(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        ApplyConventions(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ApplyConventions(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        KernSoftDeleteExtensions.ClearForceDeletes(eventData.Context);
        return base.SavedChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        KernSoftDeleteExtensions.ClearForceDeletes(eventData.Context);
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        KernSoftDeleteExtensions.ClearForceDeletes(eventData.Context);
        base.SaveChangesFailed(eventData);
    }

    public override Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        KernSoftDeleteExtensions.ClearForceDeletes(eventData.Context);
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    private void ApplyConventions(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        DateTimeOffset? cachedNow = null;
        HashSet<object>? forceDeletes = KernSoftDeleteExtensions.TryGetForceDeletes(context);

        foreach (EntityEntry entry in context.ChangeTracker.Entries())
        {
            EntityState state = entry.State;
            if (state is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            if (state == EntityState.Deleted && entry.Entity is ISoftDeletable softDeletable)
            {
                if (forceDeletes is not null && forceDeletes.Remove(entry.Entity))
                {
                    continue;
                }

                DateTimeOffset now = cachedNow ??= _timeProvider.GetUtcNow();
                entry.State = EntityState.Modified;
                softDeletable.DeletedAt = now;
                if (entry.Entity is ITimestampedEntity deletedTimestamped)
                {
                    deletedTimestamped.UpdatedAt = now;
                    entry.Property(nameof(ITimestampedEntity.CreatedAt)).IsModified = false;
                }

                continue;
            }

            if (entry.Entity is ITimestampedEntity timestamped)
            {
                DateTimeOffset now = cachedNow ??= _timeProvider.GetUtcNow();
                if (state == EntityState.Added)
                {
                    if (timestamped.CreatedAt == default)
                    {
                        timestamped.CreatedAt = now;
                    }

                    timestamped.UpdatedAt = now;
                }
                else if (state == EntityState.Modified)
                {
                    timestamped.UpdatedAt = now;
                    entry.Property(nameof(ITimestampedEntity.CreatedAt)).IsModified = false;
                }
            }
        }
    }
}

/// <summary>
/// Helpers for permanently deleting or restoring <see cref="ISoftDeletable"/> entities.
/// </summary>
public static class KernSoftDeleteExtensions
{
    // ConditionalWeakTable scopes force-delete marks to the specific DbContext instance and releases automatically on GC.
    private static readonly ConditionalWeakTable<DbContext, HashSet<object>> _forceDeletes = [];

    /// <summary>
    /// Marks <paramref name="entity"/> for permanent SQL <c>DELETE</c> on the next <c>SaveChanges</c> call,
    /// bypassing <see cref="KernEntityConventionsInterceptor"/> soft-delete interception.
    /// </summary>
    public static EntityEntry<TEntity> ForceRemove<TEntity>(this DbContext context, TEntity entity)
        where TEntity : class, ISoftDeletable
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);

        HashSet<object> set = _forceDeletes.GetValue(context, static _ => new HashSet<object>(ReferenceEqualityComparer.Instance));
        set.Add(entity);
        return context.Remove(entity);
    }

    /// <summary>
    /// Restores a soft-deleted entity by clearing <see cref="ISoftDeletable.DeletedAt"/> and marking it modified.
    /// </summary>
    public static EntityEntry<TEntity> Restore<TEntity>(this DbContext context, TEntity entity)
        where TEntity : class, ISoftDeletable
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);

        entity.DeletedAt = null;
        return context.Update(entity);
    }

    internal static HashSet<object>? TryGetForceDeletes(DbContext context) =>
        _forceDeletes.TryGetValue(context, out HashSet<object>? set) && set.Count > 0 ? set : null;

    internal static void ClearForceDeletes(DbContext? context)
    {
        if (context is not null && _forceDeletes.TryGetValue(context, out HashSet<object>? set))
        {
            set.Clear();
        }
    }
}
