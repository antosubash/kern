namespace Kern.Data.Conventions;

/// <summary>
/// Marks an EF Core entity whose <see cref="CreatedAt"/> and <see cref="UpdatedAt"/> UTC timestamps
/// are maintained automatically by <see cref="KernEntityConventionsInterceptor"/> using the injected <see cref="TimeProvider"/>.
/// </summary>
public interface ITimestampedEntity
{
    DateTimeOffset CreatedAt { get; set; }

    DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Marks an EF Core entity that supports soft deletion via <see cref="DeletedAt"/>.
/// Calls to <c>DbContext.Remove</c> set <see cref="DeletedAt"/> instead of issuing a SQL <c>DELETE</c>,
/// unless <see cref="KernSoftDeleteExtensions.ForceRemove{TEntity}"/> is called.
/// </summary>
public interface ISoftDeletable
{
    DateTimeOffset? DeletedAt { get; set; }
}

/// <summary>
/// Marks an EF Core entity protected by PostgreSQL's native <c>xmin</c> system column for
/// optimistic concurrency control (zero extra migration columns).
/// </summary>
public interface IConcurrencyEntity
{
    uint RowVersion { get; set; }
}
