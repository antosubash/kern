using Kern.Core.Notifications;

namespace Kern.Data.Notifications;

/// <summary>
/// Configuration for <see cref="KernNotificationsPackage"/> and <see cref="KernNotificationsExtensions.AddKernNotifications"/>.
/// </summary>
public sealed class KernNotificationsDataOptions
{
    /// <summary>
    /// PostgreSQL connection string for <see cref="PostgresNotificationStore"/>.
    /// When <see langword="null"/>, <see cref="InMemoryNotificationStore"/> is registered for tests and zero-config local dev.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Uses the injected <see cref="TimeProvider"/> instead of PostgreSQL <c>now()</c>. Intended strictly for deterministic tests.
    /// </summary>
    public bool UseClientClock { get; set; }

    public IReadOnlyList<string> DefaultChannels
    {
        get => Core.DefaultChannels;
        set => Core.DefaultChannels = value;
    }

    public string QueueName
    {
        get => Core.QueueName;
        set => Core.QueueName = value;
    }

    public int MaxAttempts
    {
        get => Core.MaxAttempts;
        set => Core.MaxAttempts = value;
    }

    public int MaxRecipientIdLength
    {
        get => Core.MaxRecipientIdLength;
        set => Core.MaxRecipientIdLength = value;
    }

    public int MaxTypeLength
    {
        get => Core.MaxTypeLength;
        set => Core.MaxTypeLength = value;
    }

    public int MaxTitleLength
    {
        get => Core.MaxTitleLength;
        set => Core.MaxTitleLength = value;
    }

    public int MaxBodyLength
    {
        get => Core.MaxBodyLength;
        set => Core.MaxBodyLength = value;
    }

    public int MaxHrefLength
    {
        get => Core.MaxHrefLength;
        set => Core.MaxHrefLength = value;
    }

    public int MaxDataBytes
    {
        get => Core.MaxDataBytes;
        set => Core.MaxDataBytes = value;
    }

    public int MaxChannelsPerNotification
    {
        get => Core.MaxChannelsPerNotification;
        set => Core.MaxChannelsPerNotification = value;
    }

    public int DefaultPageSize
    {
        get => Core.DefaultPageSize;
        set => Core.DefaultPageSize = value;
    }

    public int MaxPageSize
    {
        get => Core.MaxPageSize;
        set => Core.MaxPageSize = value;
    }

    public bool UseJobsQueue
    {
        get => Core.UseJobsQueue;
        set => Core.UseJobsQueue = value;
    }

    internal KernNotificationOptions Core { get; } = new();
}
