using System.Collections.Concurrent;

namespace Kern.Core.Events;

/// <summary>
/// Immutable, thread-safe registry of registered event listeners. Resolves concrete and interface/base-type
/// listeners once per concrete event type without assembly scanning.
/// </summary>
public sealed class KernEventRegistry
{
    private readonly List<KernEventListenerDescriptor> _orderedDescriptors;
    private readonly ConcurrentDictionary<Type, IReadOnlyList<KernEventListenerDescriptor>> _cache = new();

    public KernEventRegistry(IEnumerable<KernEventListenerDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);

        List<KernEventListenerDescriptor> packageListeners = [];
        List<KernEventListenerDescriptor> appListeners = [];

        foreach (KernEventListenerDescriptor descriptor in descriptors)
        {
            ArgumentNullException.ThrowIfNull(descriptor);

            if (descriptor.Source == KernEventListenerSource.Package)
            {
                packageListeners.Add(descriptor);
            }
            else
            {
                appListeners.Add(descriptor);
            }
        }

        packageListeners.AddRange(appListeners);
        _orderedDescriptors = packageListeners;
    }

    public IReadOnlyList<KernEventListenerDescriptor> AllDescriptors => _orderedDescriptors;

    public IReadOnlyList<KernEventListenerDescriptor> GetListeners(Type eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);

        return _cache.GetOrAdd(eventType, ResolveListeners);
    }

    public bool HasListeners(Type eventType) => GetListeners(eventType).Count > 0;

    private IReadOnlyList<KernEventListenerDescriptor> ResolveListeners(Type concreteEventType)
    {
        List<KernEventListenerDescriptor>? matched = null;

        for (int index = 0; index < _orderedDescriptors.Count; index++)
        {
            KernEventListenerDescriptor descriptor = _orderedDescriptors[index];
            if (descriptor.EventType.IsAssignableFrom(concreteEventType))
            {
                matched ??= [];
                matched.Add(descriptor);
            }
        }

        return matched is null ? [] : matched;
    }
}
