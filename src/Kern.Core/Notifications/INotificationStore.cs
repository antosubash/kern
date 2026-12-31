using Kern.Core.Pagination;

namespace Kern.Core.Notifications;

/// <summary>
/// Multi-node storage contract for persisted notifications and per-user channel preferences.
/// Implemented by <see cref="InMemoryNotificationStore"/> (fakes/tests) and <c>PostgresNotificationStore</c>.
/// </summary>
public interface INotificationStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts a notification record idempotently by <see cref="NotificationRecord.Id"/>.
    /// Returns <see langword="true"/> when inserted, or <see langword="false"/> if the ID already existed.
    /// </summary>
    Task<bool> CreateAsync(NotificationRecord record, CancellationToken cancellationToken = default);

    Task<NotificationRecord?> GetByIdAsync(
        Guid id,
        string recipientId,
        CancellationToken cancellationToken = default);

    Task<bool> MarkAsReadAsync(
        Guid id,
        string recipientId,
        CancellationToken cancellationToken = default);

    Task<int> MarkAllAsReadAsync(
        string recipientId,
        CancellationToken cancellationToken = default);

    Task<long> GetUnreadCountAsync(
        string recipientId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NotificationRecord>> ListRecentAsync(
        string recipientId,
        int limit,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default);

    Task<Paginated<NotificationRecord>> GetPageAsync(
        string recipientId,
        int page,
        int perPage,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default);

    Task<CursorPage<NotificationRecord>> GetCursorPageAsync(
        string recipientId,
        CursorQuery cursorQuery,
        IKernCursorCodec cursorCodec,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NotificationPreference>> GetPreferencesAsync(
        string recipientId,
        CancellationToken cancellationToken = default);

    Task<NotificationPreference> SetPreferenceAsync(
        string recipientId,
        string channel,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<bool> IsChannelEnabledAsync(
        string recipientId,
        string channel,
        CancellationToken cancellationToken = default);
}
