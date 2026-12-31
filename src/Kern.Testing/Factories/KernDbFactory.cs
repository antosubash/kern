using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;

namespace Kern.Testing.Factories;

/// <summary>
/// Base class for EF Core-backed test data factories that persist generated entities into a <see cref="DbContext"/>.
/// </summary>
/// <typeparam name="TEntity">The EF Core entity type produced by the factory.</typeparam>
/// <typeparam name="TContext">The <see cref="DbContext"/> type used to persist entities.</typeparam>
public abstract class KernDbFactory<TEntity, TContext> : KernFactory<TEntity>
    where TEntity : class
    where TContext : DbContext
{
    private ImmutableArray<Func<TEntity, TContext, CancellationToken, Task>> _afterCreating = [];

    protected KernDbFactory(TimeProvider? timeProvider = null)
        : base(timeProvider)
    {
    }

    /// <inheritdoc />
    public override KernDbFactory<TEntity, TContext> State(Func<TEntity, TEntity> mutator)
    {
        return (KernDbFactory<TEntity, TContext>)base.State(mutator);
    }

    /// <inheritdoc />
    public override KernDbFactory<TEntity, TContext> State(Func<TEntity, int, TEntity> indexedMutator)
    {
        return (KernDbFactory<TEntity, TContext>)base.State(indexedMutator);
    }

    /// <inheritdoc />
    public override KernDbFactory<TEntity, TContext> With(Action<TEntity> configure)
    {
        return (KernDbFactory<TEntity, TContext>)base.With(configure);
    }

    /// <inheritdoc />
    public override KernDbFactory<TEntity, TContext> Sequence(params Func<TEntity, TEntity>[] states)
    {
        return (KernDbFactory<TEntity, TContext>)base.Sequence(states);
    }

    /// <inheritdoc />
    public override KernDbFactory<TEntity, TContext> AfterMaking(Action<TEntity> callback)
    {
        return (KernDbFactory<TEntity, TContext>)base.AfterMaking(callback);
    }

    /// <summary>
    /// Returns a cloned factory with an asynchronous callback invoked after an entity is persisted.
    /// </summary>
    public virtual KernDbFactory<TEntity, TContext> AfterCreating(
        Func<TEntity, TContext, CancellationToken, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        KernDbFactory<TEntity, TContext> clone = (KernDbFactory<TEntity, TContext>)Clone();
        clone._afterCreating = _afterCreating.Add(callback);
        return clone;
    }

    /// <summary>
    /// Builds and persists a single entity, then runs registered <see cref="AfterCreating"/> callbacks.
    /// </summary>
    public async Task<TEntity> CreateAsync(TContext dbContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        TEntity entity = Make();
        dbContext.Set<TEntity>().Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);

        foreach (Func<TEntity, TContext, CancellationToken, Task> callback in _afterCreating)
        {
            await callback(entity, dbContext, cancellationToken);
        }

        return entity;
    }

    /// <summary>
    /// Builds and persists <paramref name="count"/> entities in a single batch, then runs registered <see cref="AfterCreating"/> callbacks.
    /// </summary>
    public async Task<IReadOnlyList<TEntity>> CreateManyAsync(
        TContext dbContext,
        int count,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (count == 0)
        {
            return [];
        }

        IReadOnlyList<TEntity> entities = MakeMany(count);
        dbContext.Set<TEntity>().AddRange(entities);
        await dbContext.SaveChangesAsync(cancellationToken);

        if (!_afterCreating.IsEmpty)
        {
            foreach (TEntity entity in entities)
            {
                foreach (Func<TEntity, TContext, CancellationToken, Task> callback in _afterCreating)
                {
                    await callback(entity, dbContext, cancellationToken);
                }
            }
        }

        return entities;
    }
}
