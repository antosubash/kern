namespace Kern.Core.Events;

public enum KernEventListenerMode
{
    Sync = 0,
    AtDispatch = 1,
    Queued = 2,
}

public enum KernEventListenerSource
{
    Package = 0,
    Application = 1,
}

/// <summary>
/// Immutable descriptor for a registered event listener.
/// </summary>
public sealed class KernEventListenerDescriptor
{
    public KernEventListenerDescriptor(
        Type eventType,
        string eventName,
        Type? listenerType,
        string listenerName,
        KernEventListenerMode mode,
        KernEventListenerSource source,
        Func<IServiceProvider, object, CancellationToken, Task> executeAsync,
        string? queueName = null,
        object? extensionMetadata = null)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentException.ThrowIfNullOrWhiteSpace(listenerName);
        ArgumentNullException.ThrowIfNull(executeAsync);

        EventType = eventType;
        EventName = eventName;
        ListenerType = listenerType;
        ListenerName = listenerName;
        Mode = mode;
        Source = source;
        ExecuteAsync = executeAsync;
        QueueName = queueName;
        ExtensionMetadata = extensionMetadata;
    }

    public Type EventType { get; }

    public string EventName { get; }

    public Type? ListenerType { get; }

    public string ListenerName { get; }

    public KernEventListenerMode Mode { get; }

    public KernEventListenerSource Source { get; }

    public string? QueueName { get; }

    public Func<IServiceProvider, object, CancellationToken, Task> ExecuteAsync { get; }

    public object? ExtensionMetadata { get; }

    internal KernEventListenerDescriptor WithSource(KernEventListenerSource source) =>
        new(
            EventType,
            EventName,
            ListenerType,
            ListenerName,
            Mode,
            source,
            ExecuteAsync,
            QueueName,
            ExtensionMetadata);
}
