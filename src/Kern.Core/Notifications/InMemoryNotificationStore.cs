using System.Globalization;
using Kern.Core.Pagination;

namespace Kern.Core.Notifications;

/// <summary>
/// Thread-safe in-memory fake implementing <see cref="INotificationStore"/> with full behavioral parity
/// against <c>PostgresNotificationStore</c> for deterministic unit tests and zero-config local dev.
/// </summary>
public sealed class InMemoryNotificationStore : INotificationStore
{
    private const string _sortKey = "createdAt";

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, NotificationRecord> _notifications = [];
    private readonly Dictionary<(string RecipientId, string Channel), NotificationPreference> _preferences = [];
    private readonly TimeProvider _timeProvider;
    private readonly KernNotificationOptions _options;

    public InMemoryNotificationStore(
        TimeProvider? timeProvider = null,
        KernNotificationOptions? options = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new KernNotificationOptions();
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<bool> CreateAsync(NotificationRecord record, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NotificationRecord normalized = KernNotificationValidation.ValidateAndNormalizeRecord(record, _options, _timeProvider);

        lock (_gate)
        {
            if (_notifications.ContainsKey(normalized.Id))
            {
                return Task.FromResult(false);
            }

            _notifications[normalized.Id] = CloneRecord(normalized);
            return Task.FromResult(true);
        }
    }

    public Task<NotificationRecord?> GetByIdAsync(
        Guid id,
        string recipientId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);

        lock (_gate)
        {
            if (_notifications.TryGetValue(id, out NotificationRecord? record) &&
                string.Equals(record.RecipientId, normalizedRecipient, StringComparison.Ordinal))
            {
                return Task.FromResult<NotificationRecord?>(CloneRecord(record));
            }

            return Task.FromResult<NotificationRecord?>(null);
        }
    }

    public Task<bool> MarkAsReadAsync(
        Guid id,
        string recipientId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();

        lock (_gate)
        {
            if (!_notifications.TryGetValue(id, out NotificationRecord? existing) ||
                !string.Equals(existing.RecipientId, normalizedRecipient, StringComparison.Ordinal) ||
                existing.ReadAt is not null)
            {
                return Task.FromResult(false);
            }

            _notifications[id] = existing with { ReadAt = now };
            return Task.FromResult(true);
        }
    }

    public Task<int> MarkAllAsReadAsync(string recipientId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();

        lock (_gate)
        {
            int updated = 0;
            Guid[] ids = [.. _notifications.Keys];
            for (int index = 0; index < ids.Length; index++)
            {
                Guid id = ids[index];
                NotificationRecord record = _notifications[id];
                if (string.Equals(record.RecipientId, normalizedRecipient, StringComparison.Ordinal) &&
                    record.ReadAt is null)
                {
                    _notifications[id] = record with { ReadAt = now };
                    updated++;
                }
            }

            return Task.FromResult(updated);
        }
    }

    public Task<long> GetUnreadCountAsync(string recipientId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);

        lock (_gate)
        {
            long count = 0;
            foreach (NotificationRecord record in _notifications.Values)
            {
                if (string.Equals(record.RecipientId, normalizedRecipient, StringComparison.Ordinal) &&
                    record.ReadAt is null)
                {
                    count++;
                }
            }

            return Task.FromResult(count);
        }
    }

    public Task<IReadOnlyList<NotificationRecord>> ListRecentAsync(
        string recipientId,
        int limit,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, _options.MaxPageSize);

        lock (_gate)
        {
            List<NotificationRecord> ordered = QueryOrderedLocked(normalizedRecipient, unreadOnly);
            int take = Math.Min(limit, ordered.Count);
            List<NotificationRecord> result = new(take);
            for (int index = 0; index < take; index++)
            {
                result.Add(CloneRecord(ordered[index]));
            }

            return Task.FromResult<IReadOnlyList<NotificationRecord>>(result);
        }
    }

    public Task<Paginated<NotificationRecord>> GetPageAsync(
        string recipientId,
        int page,
        int perPage,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        KernNotificationValidation.ValidatePagination(page, perPage, _options);

        lock (_gate)
        {
            List<NotificationRecord> ordered = QueryOrderedLocked(normalizedRecipient, unreadOnly);
            long total = ordered.Count;
            long offset = (long)(page - 1) * perPage;
            if (total == 0 || offset >= total || offset > int.MaxValue)
            {
                return Task.FromResult(Paginated.Create<NotificationRecord>([], page, perPage, total));
            }

            List<NotificationRecord> items = ordered
                .Skip((int)offset)
                .Take(perPage)
                .Select(CloneRecord)
                .ToList();

            return Task.FromResult(Paginated.Create<NotificationRecord>(items, page, perPage, total));
        }
    }

    public Task<CursorPage<NotificationRecord>> GetCursorPageAsync(
        string recipientId,
        CursorQuery cursorQuery,
        IKernCursorCodec cursorCodec,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(cursorQuery);
        ArgumentNullException.ThrowIfNull(cursorCodec);
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        KernNotificationValidation.ValidatePagination(1, cursorQuery.PerPage, _options);

        CursorPayload? decoded = null;
        if (cursorQuery.Cursor is not null)
        {
            if (!KernCursorKeyConverter.TryValidateCursor(
                cursorCodec,
                cursorQuery.Cursor,
                KernNotificationDefaults.CursorPurpose,
                _sortKey,
                cursorQuery.Direction,
                out decoded,
                out string? error))
            {
                throw new FormatException(error ?? "Cursor is invalid or has been tampered with.");
            }
        }

        bool isBackward = decoded?.IsBackward ?? false;
        bool effectiveDescending = (cursorQuery.Direction == SortDirection.Descending) ^ isBackward;

        DateTimeOffset cursorCreatedAt = default;
        Guid cursorId = default;
        if (decoded is not null)
        {
            if (!KernCursorKeyConverter.TryParse(decoded.Value, out cursorCreatedAt) ||
                !KernCursorKeyConverter.TryParse(decoded.Id, out cursorId))
            {
                throw new FormatException("Cursor contains incompatible notification key values.");
            }
        }

        lock (_gate)
        {
            IEnumerable<NotificationRecord> source = _notifications.Values
                .Where(r =>
                    string.Equals(r.RecipientId, normalizedRecipient, StringComparison.Ordinal) &&
                    (!unreadOnly || r.ReadAt is null));

            if (decoded is not null)
            {
                source = effectiveDescending
                    ? source.Where(r => r.CreatedAt < cursorCreatedAt || (r.CreatedAt == cursorCreatedAt && r.Id.CompareTo(cursorId) < 0))
                    : source.Where(r => r.CreatedAt > cursorCreatedAt || (r.CreatedAt == cursorCreatedAt && r.Id.CompareTo(cursorId) > 0));
            }

            List<NotificationRecord> fetched = (effectiveDescending
                ? source.OrderByDescending(static r => r.CreatedAt).ThenByDescending(static r => r.Id)
                : source.OrderBy(static r => r.CreatedAt).ThenBy(static r => r.Id))
                .Take(cursorQuery.PerPage + 1)
                .Select(CloneRecord)
                .ToList();

            bool hasExtra = fetched.Count > cursorQuery.PerPage;
            if (hasExtra)
            {
                fetched.RemoveAt(fetched.Count - 1);
            }

            if (isBackward)
            {
                fetched.Reverse();
            }

            bool hasMore = isBackward ? decoded is not null : hasExtra;
            bool hasPrevious = isBackward ? hasExtra : decoded is not null;

            string? nextCursor = null;
            string? prevCursor = null;
            if (fetched.Count > 0)
            {
                NotificationRecord first = fetched[0];
                NotificationRecord last = fetched[^1];
                if (hasMore)
                {
                    nextCursor = cursorCodec.Encode(
                        new CursorPayload(
                            Version: 1,
                            _sortKey,
                            cursorQuery.Direction,
                            IsBackward: false,
                            last.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                            last.Id.ToString("D", CultureInfo.InvariantCulture)),
                        KernNotificationDefaults.CursorPurpose);
                }

                if (hasPrevious)
                {
                    prevCursor = cursorCodec.Encode(
                        new CursorPayload(
                            Version: 1,
                            _sortKey,
                            cursorQuery.Direction,
                            IsBackward: true,
                            first.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                            first.Id.ToString("D", CultureInfo.InvariantCulture)),
                        KernNotificationDefaults.CursorPurpose);
                }
            }

            return Task.FromResult(CursorPage.Create<NotificationRecord>(fetched, cursorQuery.PerPage, nextCursor, prevCursor, hasMore));
        }
    }

    public Task<IReadOnlyList<NotificationPreference>> GetPreferencesAsync(
        string recipientId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);

        lock (_gate)
        {
            List<NotificationPreference> result = _preferences.Values
                .Where(p => string.Equals(p.RecipientId, normalizedRecipient, StringComparison.Ordinal))
                .OrderBy(static p => p.Channel, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult<IReadOnlyList<NotificationPreference>>(result);
        }
    }

    public Task<NotificationPreference> SetPreferenceAsync(
        string recipientId,
        string channel,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        string normalizedChannel = KernNotificationValidation.NormalizeChannelName(channel);
        DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();

        lock (_gate)
        {
            NotificationPreference preference = new(normalizedRecipient, normalizedChannel, enabled, now);
            _preferences[(normalizedRecipient, normalizedChannel)] = preference;
            return Task.FromResult(preference);
        }
    }

    public Task<bool> IsChannelEnabledAsync(
        string recipientId,
        string channel,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        string normalizedChannel = KernNotificationValidation.NormalizeChannelName(channel);

        lock (_gate)
        {
            return Task.FromResult(
                !_preferences.TryGetValue((normalizedRecipient, normalizedChannel), out NotificationPreference? preference) ||
                preference.Enabled);
        }
    }

    private List<NotificationRecord> QueryOrderedLocked(string recipientId, bool unreadOnly) =>
        _notifications.Values
            .Where(r =>
                string.Equals(r.RecipientId, recipientId, StringComparison.Ordinal) &&
                (!unreadOnly || r.ReadAt is null))
            .OrderByDescending(static r => r.CreatedAt)
            .ThenByDescending(static r => r.Id)
            .ToList();

    private static NotificationRecord CloneRecord(NotificationRecord record) =>
        record with
        {
            Data = new Dictionary<string, string>(record.Data, StringComparer.Ordinal),
        };
}
