namespace Kern.Core.Events;

/// <summary>
/// Validates <see cref="KernEventsOptions"/> at startup before the first request is served.
/// </summary>
public static class KernEventsValidator
{
    public static void Validate(KernEventsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        for (int index = 0; index < options.Listeners.Count; index++)
        {
            KernEventListenerDescriptor descriptor = options.Listeners[index];
            if (descriptor is null)
            {
                errors.Add($"Event listener at index {index} must not be null.");
                continue;
            }

            if (descriptor.EventType.ContainsGenericParameters)
            {
                errors.Add($"Event listener '{descriptor.ListenerName}' cannot bind to open generic event type '{descriptor.EventName}'.");
            }

            if (descriptor.ListenerType is not null &&
                (descriptor.ListenerType.IsAbstract || descriptor.ListenerType.IsInterface || descriptor.ListenerType.ContainsGenericParameters))
            {
                errors.Add($"Event listener type '{descriptor.ListenerName}' must be a concrete, closed type.");
            }

            if (descriptor.QueueName is not null && string.IsNullOrWhiteSpace(descriptor.QueueName))
            {
                errors.Add($"Queued event listener '{descriptor.ListenerName}' must not specify an empty or whitespace queue name.");
            }
        }

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }
}
