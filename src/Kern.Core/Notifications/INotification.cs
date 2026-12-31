namespace Kern.Core.Notifications;

/// <summary>
/// Describes a user-facing notification that can be routed across one or more channels.
/// </summary>
public interface INotification
{
    string Type { get; }

    string Title { get; }

    string Body { get; }

    string? Href => null;

    /// <summary>
    /// Optional explicit channel list. When <see langword="null"/>, <see cref="KernNotificationOptions.DefaultChannels"/> is used.
    /// </summary>
    IReadOnlyList<string>? Channels => null;

    /// <summary>
    /// Optional string metadata persisted with the database notification. Never include secrets or PII in telemetry.
    /// </summary>
    IReadOnlyDictionary<string, string>? Data => null;
}
