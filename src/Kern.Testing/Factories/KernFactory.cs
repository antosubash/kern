using System.Collections.Immutable;

namespace Kern.Testing.Factories;

/// <summary>
/// Base class for deterministic, immutable test data factories with zero global mutable state.
/// </summary>
/// <typeparam name="TModel">The model type produced by the factory.</typeparam>
public abstract class KernFactory<TModel>
{
    private int _sequence;
    private ImmutableArray<Func<TModel, int, TModel>> _states = [];
    private ImmutableArray<Action<TModel>> _afterMaking = [];

    protected KernFactory(TimeProvider? timeProvider = null)
    {
        TimeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets the clock injected into this factory instance.
    /// </summary>
    protected TimeProvider TimeProvider { get; }

    /// <summary>
    /// Builds the default model instance for the given 1-based sequence number.
    /// </summary>
    protected abstract TModel Definition(int sequence);

    /// <summary>
    /// Returns a cloned factory with an additional state mutator applied after <see cref="Definition"/>.
    /// </summary>
    public virtual KernFactory<TModel> State(Func<TModel, TModel> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        return State((model, _) => mutator(model));
    }

    /// <summary>
    /// Returns a cloned factory with an additional sequence-aware state mutator applied after <see cref="Definition"/>.
    /// </summary>
    public virtual KernFactory<TModel> State(Func<TModel, int, TModel> indexedMutator)
    {
        ArgumentNullException.ThrowIfNull(indexedMutator);

        KernFactory<TModel> clone = Clone();
        clone._states = _states.Add(indexedMutator);
        return clone;
    }

    /// <summary>
    /// Returns a cloned factory that mutates each generated model in place.
    /// </summary>
    public virtual KernFactory<TModel> With(Action<TModel> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return State(model =>
        {
            configure(model);
            return model;
        });
    }

    /// <summary>
    /// Returns a cloned factory that cycles through the supplied state mutators across generated items.
    /// </summary>
    public virtual KernFactory<TModel> Sequence(params Func<TModel, TModel>[] states)
    {
        ArgumentNullException.ThrowIfNull(states);
        if (states.Length == 0)
        {
            throw new ArgumentException("At least one state mutator must be provided.", nameof(states));
        }

        ImmutableArray<Func<TModel, TModel>> snapshot = [.. states];
        foreach (Func<TModel, TModel> state in snapshot)
        {
            ArgumentNullException.ThrowIfNull(state, nameof(states));
        }

        return State((model, sequence) =>
        {
            int index = (int)((uint)(sequence - 1) % (uint)snapshot.Length);
            return snapshot[index](model);
        });
    }

    /// <summary>
    /// Returns a cloned factory with a callback invoked after all state mutators have been applied.
    /// </summary>
    public virtual KernFactory<TModel> AfterMaking(Action<TModel> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        KernFactory<TModel> clone = Clone();
        clone._afterMaking = _afterMaking.Add(callback);
        return clone;
    }

    /// <summary>
    /// Builds a single model instance without persisting it.
    /// </summary>
    public TModel Make()
    {
        int sequence = Interlocked.Increment(ref _sequence);
        TModel model = Definition(sequence);

        foreach (Func<TModel, int, TModel> state in _states)
        {
            model = state(model, sequence);
        }

        foreach (Action<TModel> callback in _afterMaking)
        {
            callback(model);
        }

        return model;
    }

    /// <summary>
    /// Builds <paramref name="count"/> model instances without persisting them.
    /// </summary>
    public IReadOnlyList<TModel> MakeMany(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (count == 0)
        {
            return [];
        }

        TModel[] items = new TModel[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = Make();
        }

        return items;
    }

    /// <summary>
    /// Creates a shallow clone of this factory with an independent sequence counter.
    /// </summary>
    protected virtual KernFactory<TModel> Clone()
    {
        KernFactory<TModel> clone = (KernFactory<TModel>)MemberwiseClone();
        clone._sequence = 0;
        return clone;
    }
}
