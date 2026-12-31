using System.Globalization;
using Kern.Core.Notifications;
using Kern.Core.Pagination;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Notifications;

/// <summary>
/// Multi-node PostgreSQL implementation of <see cref="INotificationStore"/> using idempotent inserts,
/// ownership-scoped updates, authoritative database clocks, and parameterized keyset pagination.
/// </summary>
public sealed class PostgresNotificationStore : INotificationStore, IAsyncDisposable
{
    private const string _sortKey = "createdAt";

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly KernNotificationOptions _options;
    private bool _schemaEnsured;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);

    public PostgresNotificationStore(
        string connectionString,
        TimeProvider? timeProvider = null,
        bool useClientClock = false,
        KernNotificationOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _useClientClock = useClientClock;
        _options = options ?? new KernNotificationOptions();
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        if (_schemaEnsured)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_schemaEnsured)
            {
                return;
            }

            await PostgresNotificationSchema.EnsureAsync(_dataSource, cancellationToken);
            _schemaEnsured = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    public async Task<bool> CreateAsync(NotificationRecord record, CancellationToken cancellationToken = default)
    {
        NotificationRecord normalized = KernNotificationValidation.ValidateAndNormalizeRecord(record, _options, _timeProvider);
        string dataJson = KernNotificationValidation.SerializeDataJson(normalized.Data);

        const string sql = """
            INSERT INTO kern_notifications (id, recipient_id, type, title, body, href, data, read_at, created_at)
            VALUES (@id, @recipientId, @type, @title, @body, @href, @data, @readAt, @createdAt)
            ON CONFLICT (id) DO NOTHING;
            """;

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, normalized.Id);
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalized.RecipientId);
        command.Parameters.AddWithValue("type", NpgsqlDbType.Text, normalized.Type);
        command.Parameters.AddWithValue("title", NpgsqlDbType.Text, normalized.Title);
        command.Parameters.AddWithValue("body", NpgsqlDbType.Text, normalized.Body);
        command.Parameters.AddWithValue("href", NpgsqlDbType.Text, (object?)normalized.Href ?? DBNull.Value);
        command.Parameters.AddWithValue("data", NpgsqlDbType.Jsonb, dataJson);
        command.Parameters.AddWithValue("readAt", NpgsqlDbType.TimestampTz, normalized.ReadAt is { } readAt ? readAt : DBNull.Value);
        command.Parameters.AddWithValue("createdAt", NpgsqlDbType.TimestampTz, normalized.CreatedAt.ToUniversalTime());

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected == 1;
    }

    public async Task<NotificationRecord?> GetByIdAsync(
        Guid id,
        string recipientId,
        CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);

        const string sql = """
            SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at
            FROM kern_notifications
            WHERE id = @id AND recipient_id = @recipientId
            LIMIT 1;
            """;

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
    }

    public async Task<bool> MarkAsReadAsync(
        Guid id,
        string recipientId,
        CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);

        string sql = _useClientClock
            ? "UPDATE kern_notifications SET read_at = @now WHERE id = @id AND recipient_id = @recipientId AND read_at IS NULL;"
            : "UPDATE kern_notifications SET read_at = now() WHERE id = @id AND recipient_id = @recipientId AND read_at IS NULL;";

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
#pragma warning disable CA2100 // SQL text selects between two compile-time constant literals.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);
        if (_useClientClock)
        {
            command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, _timeProvider.GetUtcNow().ToUniversalTime());
        }

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<int> MarkAllAsReadAsync(string recipientId, CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);

        string sql = _useClientClock
            ? "UPDATE kern_notifications SET read_at = @now WHERE recipient_id = @recipientId AND read_at IS NULL;"
            : "UPDATE kern_notifications SET read_at = now() WHERE recipient_id = @recipientId AND read_at IS NULL;";

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
#pragma warning disable CA2100 // SQL text selects between two compile-time constant literals.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);
        if (_useClientClock)
        {
            command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, _timeProvider.GetUtcNow().ToUniversalTime());
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> GetUnreadCountAsync(string recipientId, CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);

        const string sql = """
            SELECT COUNT(*)
            FROM kern_notifications
            WHERE recipient_id = @recipientId AND read_at IS NULL;
            """;

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);

        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        return scalar is long count ? count : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<NotificationRecord>> ListRecentAsync(
        string recipientId,
        int limit,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, _options.MaxPageSize);

        string sql = unreadOnly
            ? """
              SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at
              FROM kern_notifications
              WHERE recipient_id = @recipientId AND read_at IS NULL
              ORDER BY created_at DESC, id DESC
              LIMIT @limit;
              """
            : """
              SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at
              FROM kern_notifications
              WHERE recipient_id = @recipientId
              ORDER BY created_at DESC, id DESC
              LIMIT @limit;
              """;

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
#pragma warning disable CA2100 // SQL text selects between two compile-time constant literals.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, limit);

        List<NotificationRecord> records = new(Math.Min(limit, 32));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(ReadRecord(reader));
        }

        return records;
    }

    public async Task<Paginated<NotificationRecord>> GetPageAsync(
        string recipientId,
        int page,
        int perPage,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        KernNotificationValidation.ValidatePagination(page, perPage, _options);

        string countSql = unreadOnly
            ? "SELECT COUNT(*) FROM kern_notifications WHERE recipient_id = @recipientId AND read_at IS NULL;"
            : "SELECT COUNT(*) FROM kern_notifications WHERE recipient_id = @recipientId;";

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);

        long total;
#pragma warning disable CA2100 // SQL text selects between two compile-time constant literals.
        await using (NpgsqlCommand countCommand = new(countSql, connection))
#pragma warning restore CA2100
        {
            countCommand.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);
            object? scalar = await countCommand.ExecuteScalarAsync(cancellationToken);
            total = scalar is long value ? value : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        }

        long offset = (long)(page - 1) * perPage;
        if (total == 0 || offset >= total || offset > int.MaxValue)
        {
            return Paginated.Create<NotificationRecord>([], page, perPage, total);
        }

        string pageSql = unreadOnly
            ? """
              SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at
              FROM kern_notifications
              WHERE recipient_id = @recipientId AND read_at IS NULL
              ORDER BY created_at DESC, id DESC
              LIMIT @limit OFFSET @offset;
              """
            : """
              SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at
              FROM kern_notifications
              WHERE recipient_id = @recipientId
              ORDER BY created_at DESC, id DESC
              LIMIT @limit OFFSET @offset;
              """;

        List<NotificationRecord> items = new(perPage);
#pragma warning disable CA2100 // SQL text selects between two compile-time constant literals.
        await using (NpgsqlCommand pageCommand = new(pageSql, connection))
#pragma warning restore CA2100
        {
            pageCommand.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);
            pageCommand.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, perPage);
            pageCommand.Parameters.AddWithValue("offset", NpgsqlDbType.Bigint, offset);

            await using NpgsqlDataReader reader = await pageCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(ReadRecord(reader));
            }
        }

        return Paginated.Create<NotificationRecord>(items, page, perPage, total);
    }

    public async Task<CursorPage<NotificationRecord>> GetCursorPageAsync(
        string recipientId,
        CursorQuery cursorQuery,
        IKernCursorCodec cursorCodec,
        bool unreadOnly = false,
        CancellationToken cancellationToken = default)
    {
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

        string sql = SelectCursorSql(unreadOnly, decoded is not null, effectiveDescending);

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
#pragma warning disable CA2100 // SQL text selects among compile-time constant literals.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, cursorQuery.PerPage + 1);
        if (decoded is not null)
        {
            command.Parameters.AddWithValue("cursorCreatedAt", NpgsqlDbType.TimestampTz, cursorCreatedAt.ToUniversalTime());
            command.Parameters.AddWithValue("cursorId", NpgsqlDbType.Uuid, cursorId);
        }

        List<NotificationRecord> fetched = new(cursorQuery.PerPage + 1);
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                fetched.Add(ReadRecord(reader));
            }
        }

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

        return CursorPage.Create<NotificationRecord>(fetched, cursorQuery.PerPage, nextCursor, prevCursor, hasMore);
    }

    public async Task<IReadOnlyList<NotificationPreference>> GetPreferencesAsync(
        string recipientId,
        CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);

        const string sql = """
            SELECT recipient_id, channel, enabled, updated_at
            FROM kern_notification_preferences
            WHERE recipient_id = @recipientId
            ORDER BY channel ASC;
            """;

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);

        List<NotificationPreference> result = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            DateTimeOffset updatedAt = await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken);
            result.Add(new NotificationPreference(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetBoolean(2),
                updatedAt.ToUniversalTime()));
        }

        return result;
    }

    public async Task<NotificationPreference> SetPreferenceAsync(
        string recipientId,
        string channel,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        string normalizedChannel = KernNotificationValidation.NormalizeChannelName(channel);

        string sql = _useClientClock
            ? """
              INSERT INTO kern_notification_preferences (recipient_id, channel, enabled, updated_at)
              VALUES (@recipientId, @channel, @enabled, @now)
              ON CONFLICT (recipient_id, channel) DO UPDATE
              SET enabled = EXCLUDED.enabled, updated_at = EXCLUDED.updated_at
              RETURNING updated_at;
              """
            : """
              INSERT INTO kern_notification_preferences (recipient_id, channel, enabled, updated_at)
              VALUES (@recipientId, @channel, @enabled, now())
              ON CONFLICT (recipient_id, channel) DO UPDATE
              SET enabled = EXCLUDED.enabled, updated_at = EXCLUDED.updated_at
              RETURNING updated_at;
              """;

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
#pragma warning disable CA2100 // SQL text selects between two compile-time constant literals.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);
        command.Parameters.AddWithValue("channel", NpgsqlDbType.Text, normalizedChannel);
        command.Parameters.AddWithValue("enabled", NpgsqlDbType.Boolean, enabled);
        if (_useClientClock)
        {
            command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, _timeProvider.GetUtcNow().ToUniversalTime());
        }

        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        DateTimeOffset updatedAt = scalar is DateTimeOffset dto
            ? dto.ToUniversalTime()
            : _timeProvider.GetUtcNow().ToUniversalTime();

        return new NotificationPreference(normalizedRecipient, normalizedChannel, enabled, updatedAt);
    }

    public async Task<bool> IsChannelEnabledAsync(
        string recipientId,
        string channel,
        CancellationToken cancellationToken = default)
    {
        string normalizedRecipient = KernNotificationValidation.ValidateRecipientId(recipientId, _options);
        string normalizedChannel = KernNotificationValidation.NormalizeChannelName(channel);

        const string sql = """
            SELECT enabled
            FROM kern_notification_preferences
            WHERE recipient_id = @recipientId AND channel = @channel
            LIMIT 1;
            """;

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("recipientId", NpgsqlDbType.Text, normalizedRecipient);
        command.Parameters.AddWithValue("channel", NpgsqlDbType.Text, normalizedChannel);

        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        return scalar is not bool enabled || enabled;
    }

    public async ValueTask DisposeAsync()
    {
        await _dataSource.DisposeAsync();
        _schemaLock.Dispose();
    }

    private static NotificationRecord ReadRecord(NpgsqlDataReader reader)
    {
        Guid id = reader.GetGuid(0);
        string recipientId = reader.GetString(1);
        string type = reader.GetString(2);
        string title = reader.GetString(3);
        string body = reader.GetString(4);
        string? href = reader.IsDBNull(5) ? null : reader.GetString(5);
        string dataJson = reader.GetString(6);
        DateTimeOffset? readAt = reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7).ToUniversalTime();
        DateTimeOffset createdAt = reader.GetFieldValue<DateTimeOffset>(8).ToUniversalTime();

        IReadOnlyDictionary<string, string> data = KernNotificationValidation.DeserializeDataJson(dataJson);
        return new NotificationRecord(id, recipientId, type, title, body, href, data, readAt, createdAt);
    }

    private static string SelectCursorSql(bool unreadOnly, bool hasCursor, bool descending)
    {
        if (!hasCursor)
        {
            return (unreadOnly, descending) switch
            {
                (true, true) => "SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at FROM kern_notifications WHERE recipient_id = @recipientId AND read_at IS NULL ORDER BY created_at DESC, id DESC LIMIT @limit;",
                (true, false) => "SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at FROM kern_notifications WHERE recipient_id = @recipientId AND read_at IS NULL ORDER BY created_at ASC, id ASC LIMIT @limit;",
                (false, true) => "SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at FROM kern_notifications WHERE recipient_id = @recipientId ORDER BY created_at DESC, id DESC LIMIT @limit;",
                (false, false) => "SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at FROM kern_notifications WHERE recipient_id = @recipientId ORDER BY created_at ASC, id ASC LIMIT @limit;",
            };
        }

        return (unreadOnly, descending) switch
        {
            (true, true) => "SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at FROM kern_notifications WHERE recipient_id = @recipientId AND read_at IS NULL AND (created_at, id) < (@cursorCreatedAt, @cursorId) ORDER BY created_at DESC, id DESC LIMIT @limit;",
            (true, false) => "SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at FROM kern_notifications WHERE recipient_id = @recipientId AND read_at IS NULL AND (created_at, id) > (@cursorCreatedAt, @cursorId) ORDER BY created_at ASC, id ASC LIMIT @limit;",
            (false, true) => "SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at FROM kern_notifications WHERE recipient_id = @recipientId AND (created_at, id) < (@cursorCreatedAt, @cursorId) ORDER BY created_at DESC, id DESC LIMIT @limit;",
            (false, false) => "SELECT id, recipient_id, type, title, body, href, data::text, read_at, created_at FROM kern_notifications WHERE recipient_id = @recipientId AND (created_at, id) > (@cursorCreatedAt, @cursorId) ORDER BY created_at ASC, id ASC LIMIT @limit;",
        };
    }
}
