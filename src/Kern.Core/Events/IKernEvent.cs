namespace Kern.Core.Events;

/// <summary>
/// Marker interface for domain events dispatched through <see cref="IKernEventDispatcher"/>.
/// </summary>
#pragma warning disable CA1040 // Intentional marker interface constraining IKernEventDispatcher and IKernEventListener<TEvent>.
public interface IKernEvent
#pragma warning restore CA1040
{
}

/// <summary>
/// Handles a domain event of type <typeparamref name="TEvent"/> within the active dependency injection scope.
/// </summary>
public interface IKernEventListener<in TEvent>
    where TEvent : IKernEvent
{
    Task HandleAsync(TEvent @event, CancellationToken cancellationToken);
}

/// <summary>
/// Dispatches domain events to registered synchronous and queued listeners.
/// </summary>
public interface IKernEventDispatcher
{
    Task DispatchAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : IKernEvent;

    bool HasListeners<TEvent>()
        where TEvent : IKernEvent;
}

/// <summary>
/// Optional interceptor registered by test harnesses to observe or suppress event delivery.
/// </summary>
public interface IKernEventDispatchInterceptor
{
    /// <summary>
    /// Records the dispatched event and returns <c>true</c> if real listeners should be suppressed.
    /// </summary>
    bool ShouldSuppress<TEvent>(TEvent @event)
        where TEvent : IKernEvent;
}
