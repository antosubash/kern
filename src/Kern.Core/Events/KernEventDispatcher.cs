using System.Diagnostics;
using Kern.Core.Diagnostics;

namespace Kern.Core.Events;

/// <summary>
/// Default scoped <see cref="IKernEventDispatcher"/> executing registered listeners in deterministic order
/// with OpenTelemetry tracing, metrics, and optional test interception.
/// </summary>
public sealed class KernEventDispatcher : IKernEventDispatcher
{
    private readonly KernEventRegistry _registry;
    private readonly IServiceProvider _services;
    private readonly IKernEventDispatchInterceptor? _interceptor;

    public KernEventDispatcher(
        KernEventRegistry registry,
        IServiceProvider services,
        IKernEventDispatchInterceptor? interceptor = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(services);

        _registry = registry;
        _services = services;
        _interceptor = interceptor;
    }

    public bool HasListeners<TEvent>()
        where TEvent : IKernEvent =>
        _registry.HasListeners(typeof(TEvent));

    public async Task DispatchAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : IKernEvent
    {
        ArgumentNullException.ThrowIfNull(@event);

        if (_interceptor is not null && _interceptor.ShouldSuppress(@event))
        {
            return;
        }

        Type runtimeType = @event.GetType();
        IReadOnlyList<KernEventListenerDescriptor> listeners = _registry.GetListeners(runtimeType);
        if (listeners.Count == 0)
        {
            return;
        }

        string eventName = KernEventsOptions.FormatTypeName(runtimeType);

        for (int index = 0; index < listeners.Count; index++)
        {
            KernEventListenerDescriptor listener = listeners[index];
            await ExecuteListenerAsync(listener, eventName, @event, _services, cancellationToken);
        }
    }

    public static async Task ExecuteListenerAsync(
        KernEventListenerDescriptor listener,
        string eventName,
        object @event,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentNullException.ThrowIfNull(services);

        string modeTag = listener.Mode switch
        {
            KernEventListenerMode.AtDispatch => "at_dispatch",
            KernEventListenerMode.Queued => "queued",
            _ => "sync",
        };

        using Activity? activity = KernDiagnostics.EventsSource.StartActivity("kern.events.dispatch");
        activity?.SetTag("kern.event.type", eventName);
        activity?.SetTag("kern.event.listener", listener.ListenerName);
        activity?.SetTag("kern.event.mode", modeTag);

        try
        {
            await listener.ExecuteAsync(services, @event, cancellationToken);

            activity?.SetTag("kern.event.outcome", "ok");
            KernDiagnostics.EventsDispatched.Add(
                1,
                new KeyValuePair<string, object?>("kern.event.type", eventName),
                new KeyValuePair<string, object?>("kern.event.mode", modeTag),
                new KeyValuePair<string, object?>("kern.event.outcome", "ok"));
        }
        catch (Exception ex)
        {
            activity?.SetTag("kern.event.outcome", "error");
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            KernDiagnostics.EventsDispatched.Add(
                1,
                new KeyValuePair<string, object?>("kern.event.type", eventName),
                new KeyValuePair<string, object?>("kern.event.mode", modeTag),
                new KeyValuePair<string, object?>("kern.event.outcome", "error"));
            throw;
        }
    }
}
