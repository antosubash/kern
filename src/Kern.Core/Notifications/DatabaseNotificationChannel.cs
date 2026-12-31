namespace Kern.Core.Notifications;

/// <summary>
/// Built-in <c>database</c> notification channel persisting records idempotently in <see cref="INotificationStore"/>.
/// </summary>
public sealed class DatabaseNotificationChannel : INotificationChannel
{
    private readonly INotificationStore _store;

    public DatabaseNotificationChannel(INotificationStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    public string Name => KernNotificationDefaults.DatabaseChannel;

    public async Task SendAsync(NotificationEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        IReadOnlyDictionary<string, string> data = envelope.Data is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(envelope.Data, StringComparer.Ordinal);

        NotificationRecord record = new(
            envelope.NotificationId,
            envelope.Recipient.UserId,
            envelope.Type,
            envelope.Title,
            envelope.Body,
            envelope.Href,
            data,
            readAt: null,
            envelope.CreatedAt);

        await _store.EnsureSchemaAsync(cancellationToken);
        _ = await _store.CreateAsync(record, cancellationToken);
    }
}
