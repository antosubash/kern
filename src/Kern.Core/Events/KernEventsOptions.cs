using Microsoft.Extensions.DependencyInjection;

namespace Kern.Core.Events;

/// <summary>
/// Configuration options for registering domain event listeners.
/// </summary>
public sealed class KernEventsOptions
{
    private readonly List<KernEventListenerDescriptor> _listeners = [];
    private readonly List<Type> _serviceTypes = [];

    internal KernEventListenerSource CurrentSource { get; set; } = KernEventListenerSource.Application;

    public IReadOnlyList<KernEventListenerDescriptor> Listeners => _listeners;

    internal IReadOnlyList<Type> ServiceTypes => _serviceTypes;

    /// <summary>
    /// Registers a synchronous listener for <typeparamref name="TEvent"/>.
    /// In transactional dispatch, this listener runs after the transaction commits.
    /// </summary>
    public KernEventsOptions Listen<TEvent, TListener>()
        where TEvent : IKernEvent
        where TListener : class, IKernEventListener<TEvent> =>
        AddTypedListener<TEvent, TListener>(KernEventListenerMode.Sync);

    /// <summary>
    /// Registers a synchronous listener that runs immediately at dispatch time, even inside an active database transaction.
    /// </summary>
    public KernEventsOptions ListenAtDispatch<TEvent, TListener>()
        where TEvent : IKernEvent
        where TListener : class, IKernEventListener<TEvent> =>
        AddTypedListener<TEvent, TListener>(KernEventListenerMode.AtDispatch);

    /// <summary>
    /// Registers a delegate listener for <typeparamref name="TEvent"/>.
    /// </summary>
    public KernEventsOptions Listen<TEvent>(
        Func<IServiceProvider, TEvent, CancellationToken, Task> handler,
        string? name = null)
        where TEvent : IKernEvent =>
        AddDelegateListener(handler, KernEventListenerMode.Sync, name);

    /// <summary>
    /// Registers an at-dispatch delegate listener for <typeparamref name="TEvent"/>.
    /// </summary>
    public KernEventsOptions ListenAtDispatch<TEvent>(
        Func<IServiceProvider, TEvent, CancellationToken, Task> handler,
        string? name = null)
        where TEvent : IKernEvent =>
        AddDelegateListener(handler, KernEventListenerMode.AtDispatch, name);

    /// <summary>
    /// Adds a custom listener descriptor (used by companion packages such as <c>Kern.Jobs</c> for queued listeners).
    /// </summary>
    public KernEventsOptions AddDescriptor(KernEventListenerDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        _listeners.Add(descriptor.WithSource(CurrentSource));
        return this;
    }

    internal void RegisterServiceType(Type serviceType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        _serviceTypes.Add(serviceType);
    }

    private KernEventsOptions AddTypedListener<TEvent, TListener>(KernEventListenerMode mode)
        where TEvent : IKernEvent
        where TListener : class, IKernEventListener<TEvent>
    {
        Type listenerType = typeof(TListener);
        _serviceTypes.Add(listenerType);

        _listeners.Add(new KernEventListenerDescriptor(
            eventType: typeof(TEvent),
            eventName: FormatTypeName(typeof(TEvent)),
            listenerType: listenerType,
            listenerName: FormatTypeName(listenerType),
            mode: mode,
            source: CurrentSource,
            executeAsync: static (services, rawEvent, cancellationToken) =>
            {
                TListener listener = services.GetRequiredService<TListener>();
                return listener.HandleAsync((TEvent)rawEvent, cancellationToken);
            }));

        return this;
    }

    private KernEventsOptions AddDelegateListener<TEvent>(
        Func<IServiceProvider, TEvent, CancellationToken, Task> handler,
        KernEventListenerMode mode,
        string? name)
        where TEvent : IKernEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        string listenerName = string.IsNullOrWhiteSpace(name)
            ? $"{handler.Method.DeclaringType?.Name ?? "Delegate"}.{handler.Method.Name}"
            : name.Trim();

        _listeners.Add(new KernEventListenerDescriptor(
            eventType: typeof(TEvent),
            eventName: FormatTypeName(typeof(TEvent)),
            listenerType: null,
            listenerName: listenerName,
            mode: mode,
            source: CurrentSource,
            executeAsync: (services, rawEvent, cancellationToken) => handler(services, (TEvent)rawEvent, cancellationToken)));

        return this;
    }

    public static string FormatTypeName(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return string.IsNullOrWhiteSpace(type.FullName) ? type.Name : type.FullName;
    }
}
