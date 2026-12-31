using Kern.Core.Events;

namespace Kern.Testing;

/// <summary>
/// Scoped observation, selective suppression, and assertion facade for domain events dispatched through
/// a <see cref="KernTestApp{TEntryPoint}"/> instance.
/// </summary>
public sealed class KernEventAssertions
{
    private readonly FakeEventState _state;

    internal KernEventAssertions(FakeEventState state)
    {
        _state = state;
    }

    public IReadOnlyList<IKernEvent> DispatchedEvents => _state.GetAll();

    /// <summary>
    /// Suppresses execution of all domain event listeners while continuing to record dispatched events.
    /// </summary>
    public void Fake() => _state.SetSuppression(FakeEventSuppressionMode.All, []);

    /// <summary>
    /// Suppresses listeners only for the specified event types; all other events run their real listeners.
    /// </summary>
    public void FakeOnly(params Type[] eventTypes)
    {
        ArgumentNullException.ThrowIfNull(eventTypes);
        ValidateEventTypes(eventTypes);
        _state.SetSuppression(FakeEventSuppressionMode.Only, eventTypes);
    }

    /// <summary>
    /// Suppresses listeners for all events except the specified event types.
    /// </summary>
    public void FakeExcept(params Type[] eventTypes)
    {
        ArgumentNullException.ThrowIfNull(eventTypes);
        ValidateEventTypes(eventTypes);
        _state.SetSuppression(FakeEventSuppressionMode.Except, eventTypes);
    }

    private static void ValidateEventTypes(Type[] eventTypes)
    {
        for (int index = 0; index < eventTypes.Length; index++)
        {
            if (eventTypes[index] is null)
            {
                throw new ArgumentNullException(nameof(eventTypes), $"Event type at index {index} must not be null.");
            }
        }
    }

    /// <summary>
    /// Restores normal listener execution while continuing to record dispatched events.
    /// </summary>
    public void StopFaking() => _state.SetSuppression(FakeEventSuppressionMode.None, []);

    /// <summary>
    /// Clears all previously recorded events without changing the current suppression mode.
    /// </summary>
    public void Clear() => _state.Clear();

    public IReadOnlyList<TEvent> Dispatched<TEvent>()
        where TEvent : IKernEvent =>
        _state.GetAll().OfType<TEvent>().ToArray();

    public TEvent AssertDispatched<TEvent>(Func<TEvent, bool>? predicate = null)
        where TEvent : IKernEvent
    {
        IReadOnlyList<IKernEvent> snapshot = _state.GetAll();
        foreach (IKernEvent item in snapshot)
        {
            if (item is TEvent typed && (predicate is null || predicate(typed)))
            {
                return typed;
            }
        }

        throw new KernAssertionException(
            $"Expected event '{typeof(TEvent).Name}' to be dispatched, but no matching event was found ({snapshot.Count} recorded).");
    }

    public void AssertDispatchedTimes<TEvent>(int expectedCount, Func<TEvent, bool>? predicate = null)
        where TEvent : IKernEvent
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedCount);

        IReadOnlyList<IKernEvent> snapshot = _state.GetAll();
        int actual = snapshot
            .OfType<TEvent>()
            .Count(ev => predicate is null || predicate(ev));

        if (actual != expectedCount)
        {
            throw new KernAssertionException(
                $"Expected event '{typeof(TEvent).Name}' to be dispatched {expectedCount} time(s), but found {actual}.");
        }
    }

    public void AssertNotDispatched<TEvent>(Func<TEvent, bool>? predicate = null)
        where TEvent : IKernEvent
    {
        IReadOnlyList<IKernEvent> snapshot = _state.GetAll();
        int actual = snapshot
            .OfType<TEvent>()
            .Count(ev => predicate is null || predicate(ev));

        if (actual > 0)
        {
            throw new KernAssertionException(
                $"Expected event '{typeof(TEvent).Name}' not to be dispatched, but found {actual} matching event(s).");
        }
    }

    public void AssertNothingDispatched()
    {
        IReadOnlyList<IKernEvent> snapshot = _state.GetAll();
        if (snapshot.Count > 0)
        {
            throw new KernAssertionException(
                $"Expected no events to be dispatched, but {snapshot.Count} event(s) were recorded.");
        }
    }
}

internal enum FakeEventSuppressionMode
{
    None = 0,
    All = 1,
    Only = 2,
    Except = 3,
}

internal sealed class FakeEventState : IKernEventDispatchInterceptor
{
    private readonly Lock _sync = new();
    private readonly List<IKernEvent> _events = [];
    private FakeEventSuppressionMode _mode = FakeEventSuppressionMode.None;
    private HashSet<Type> _filteredTypes = [];

    public bool ShouldSuppress<TEvent>(TEvent @event)
        where TEvent : IKernEvent
    {
        ArgumentNullException.ThrowIfNull(@event);

        lock (_sync)
        {
            _events.Add(@event);

            Type runtimeType = @event.GetType();
            return _mode switch
            {
                FakeEventSuppressionMode.All => true,
                FakeEventSuppressionMode.Only => MatchesFilter(runtimeType),
                FakeEventSuppressionMode.Except => !MatchesFilter(runtimeType),
                _ => false,
            };
        }
    }

    public void SetSuppression(FakeEventSuppressionMode mode, IEnumerable<Type> eventTypes)
    {
        lock (_sync)
        {
            _mode = mode;
            _filteredTypes = [.. eventTypes];
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _events.Clear();
        }
    }

    public IReadOnlyList<IKernEvent> GetAll()
    {
        lock (_sync)
        {
            return [.. _events];
        }
    }

    private bool MatchesFilter(Type runtimeType)
    {
        foreach (Type candidate in _filteredTypes)
        {
            if (candidate.IsAssignableFrom(runtimeType))
            {
                return true;
            }
        }

        return false;
    }
}
