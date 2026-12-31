using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Auth.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresAuthSessionStore : IAuthSessionStore, IAsyncDisposable
{
    private const string _insertSessionDbClockSql = """
        INSERT INTO kern_auth_sessions (id, session_key_hash, user_id, ticket, created_at, last_seen_at, expires_at, revoked_at)
        VALUES (@id, @hash, @userId, @ticket, now(), now(), @expires, NULL);
        """;

    private const string _insertSessionClientClockSql = """
        INSERT INTO kern_auth_sessions (id, session_key_hash, user_id, ticket, created_at, last_seen_at, expires_at, revoked_at)
        VALUES (@id, @hash, @userId, @ticket, @now, @now, @expires, NULL);
        """;

    private const string _selectActiveByKeyHashDbClockSql = """
        SELECT id, user_id, ticket, created_at, last_seen_at, expires_at, revoked_at
        FROM kern_auth_sessions
        WHERE session_key_hash = @hash AND revoked_at IS NULL AND expires_at > now();
        """;

    private const string _selectActiveByKeyHashClientClockSql = """
        SELECT id, user_id, ticket, created_at, last_seen_at, expires_at, revoked_at
        FROM kern_auth_sessions
        WHERE session_key_hash = @hash AND revoked_at IS NULL AND expires_at > @now;
        """;

    private const string _renewByKeyHashDbClockSql = """
        UPDATE kern_auth_sessions
        SET ticket = @ticket,
            last_seen_at = now(),
            expires_at = @expires
        WHERE session_key_hash = @hash AND revoked_at IS NULL AND expires_at > now();
        """;

    private const string _renewByKeyHashClientClockSql = """
        UPDATE kern_auth_sessions
        SET ticket = @ticket,
            last_seen_at = @now,
            expires_at = @expires
        WHERE session_key_hash = @hash AND revoked_at IS NULL AND expires_at > @now;
        """;

    private const string _revokeByKeyHashDbClockSql = """
        UPDATE kern_auth_sessions
        SET revoked_at = now()
        WHERE session_key_hash = @hash AND revoked_at IS NULL
        RETURNING id;
        """;

    private const string _revokeByKeyHashClientClockSql = """
        UPDATE kern_auth_sessions
        SET revoked_at = @now
        WHERE session_key_hash = @hash AND revoked_at IS NULL
        RETURNING id;
        """;

    private const string _revokeByIdDbClockSql = """
        UPDATE kern_auth_sessions
        SET revoked_at = now()
        WHERE id = @id AND revoked_at IS NULL;
        """;

    private const string _revokeByIdClientClockSql = """
        UPDATE kern_auth_sessions
        SET revoked_at = @now
        WHERE id = @id AND revoked_at IS NULL;
        """;

    private const string _revokeAllForUserDbClockSql = """
        UPDATE kern_auth_sessions
        SET revoked_at = now()
        WHERE user_id = @userId AND revoked_at IS NULL AND expires_at > now()
        RETURNING id;
        """;

    private const string _revokeAllForUserClientClockSql = """
        UPDATE kern_auth_sessions
        SET revoked_at = @now
        WHERE user_id = @userId AND revoked_at IS NULL AND expires_at > @now
        RETURNING id;
        """;

    private const string _revokeOtherForUserDbClockSql = """
        UPDATE kern_auth_sessions
        SET revoked_at = now()
        WHERE user_id = @userId AND id <> @exceptId AND revoked_at IS NULL AND expires_at > now()
        RETURNING id;
        """;

    private const string _revokeOtherForUserClientClockSql = """
        UPDATE kern_auth_sessions
        SET revoked_at = @now
        WHERE user_id = @userId AND id <> @exceptId AND revoked_at IS NULL AND expires_at > @now
        RETURNING id;
        """;

    private const string _listActiveAllDbClockSql = """
        SELECT id, user_id, created_at, last_seen_at, expires_at, revoked_at
        FROM kern_auth_sessions
        WHERE revoked_at IS NULL AND expires_at > now()
        ORDER BY last_seen_at DESC, id ASC
        LIMIT @limit;
        """;

    private const string _listActiveAllClientClockSql = """
        SELECT id, user_id, created_at, last_seen_at, expires_at, revoked_at
        FROM kern_auth_sessions
        WHERE revoked_at IS NULL AND expires_at > @now
        ORDER BY last_seen_at DESC, id ASC
        LIMIT @limit;
        """;

    private const string _listActiveByUserDbClockSql = """
        SELECT id, user_id, created_at, last_seen_at, expires_at, revoked_at
        FROM kern_auth_sessions
        WHERE revoked_at IS NULL AND expires_at > now() AND user_id = @userId
        ORDER BY last_seen_at DESC, id ASC
        LIMIT @limit;
        """;

    private const string _listActiveByUserClientClockSql = """
        SELECT id, user_id, created_at, last_seen_at, expires_at, revoked_at
        FROM kern_auth_sessions
        WHERE revoked_at IS NULL AND expires_at > @now AND user_id = @userId
        ORDER BY last_seen_at DESC, id ASC
        LIMIT @limit;
        """;

    private const string _pruneExpiredDbClockSql = """
        DELETE FROM kern_auth_sessions
        WHERE revoked_at IS NOT NULL OR expires_at <= now();
        """;

    private const string _pruneExpiredClientClockSql = """
        DELETE FROM kern_auth_sessions
        WHERE revoked_at IS NOT NULL OR expires_at <= @now;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly bool _ownsDataSource;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresAuthSessionStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(KernDataExtensions.ApplyDefaultPerformanceSettings(connectionString));
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _ownsDataSource = true;
    }

    internal PostgresAuthSessionStore(
        NpgsqlDataSource dataSource,
        TimeProvider timeProvider,
        bool useClientClock = false,
        bool ownsDataSource = false)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _dataSource = dataSource;
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _ownsDataSource = ownsDataSource;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);
    }

    public async Task CreateAsync(
        Guid sessionId,
        string sessionKeyHash,
        string userId,
        byte[] ticketBytes,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateSessionId(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ValidateTicketBytes(ticketBytes);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _insertSessionDbClockSql,
            _insertSessionClientClockSql,
            ("id", NpgsqlDbType.Uuid, sessionId),
            ("hash", NpgsqlDbType.Text, sessionKeyHash),
            ("userId", NpgsqlDbType.Text, userId),
            ("ticket", NpgsqlDbType.Bytea, ticketBytes),
            ("expires", NpgsqlDbType.TimestampTz, expiresAt.ToUniversalTime()));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AuthSessionRecord?> GetActiveByKeyHashAsync(
        string sessionKeyHash,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _selectActiveByKeyHashDbClockSql,
            _selectActiveByKeyHashClientClockSql,
            ("hash", NpgsqlDbType.Text, sessionKeyHash));

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(
            System.Data.CommandBehavior.SingleRow,
            cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadSessionRecord(reader);
    }

    private static AuthSessionRecord ReadSessionRecord(NpgsqlDataReader reader)
    {
        DateTimeOffset? revokedAt = reader.IsDBNull(6)
            ? null
            : reader.GetFieldValue<DateTimeOffset>(6);

        return new AuthSessionRecord(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetFieldValue<byte[]>(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            revokedAt);
    }

    public async Task<bool> RenewByKeyHashAsync(
        string sessionKeyHash,
        byte[] ticketBytes,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        ValidateTicketBytes(ticketBytes);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _renewByKeyHashDbClockSql,
            _renewByKeyHashClientClockSql,
            ("hash", NpgsqlDbType.Text, sessionKeyHash),
            ("ticket", NpgsqlDbType.Bytea, ticketBytes),
            ("expires", NpgsqlDbType.TimestampTz, expiresAt.ToUniversalTime()));

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected > 0;
    }

    public async Task<Guid?> RevokeByKeyHashAsync(
        string sessionKeyHash,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _revokeByKeyHashDbClockSql,
            _revokeByKeyHashClientClockSql,
            ("hash", NpgsqlDbType.Text, sessionKeyHash));

        return await command.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    public async Task<bool> RevokeByIdAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateSessionId(sessionId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _revokeByIdDbClockSql,
            _revokeByIdClientClockSql,
            ("id", NpgsqlDbType.Uuid, sessionId));

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected > 0;
    }

    public async Task<IReadOnlyList<Guid>> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _revokeAllForUserDbClockSql,
            _revokeAllForUserClientClockSql,
            ("userId", NpgsqlDbType.Text, userId));

        List<Guid> revokedIds = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            revokedIds.Add(reader.GetGuid(0));
        }

        return revokedIds;
    }

    public async Task<IReadOnlyList<Guid>> RevokeOtherForUserAsync(
        string userId,
        Guid exceptSessionId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (exceptSessionId == Guid.Empty)
        {
            return await RevokeAllForUserAsync(userId, cancellationToken);
        }

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _revokeOtherForUserDbClockSql,
            _revokeOtherForUserClientClockSql,
            ("userId", NpgsqlDbType.Text, userId),
            ("exceptId", NpgsqlDbType.Uuid, exceptSessionId));

        List<Guid> revokedIds = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            revokedIds.Add(reader.GetGuid(0));
        }

        return revokedIds;
    }

    public async Task<IReadOnlyList<AuthSessionSummary>> ListActiveAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (userId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = userId is null
            ? ClockedCommand(
                connection,
                _listActiveAllDbClockSql,
                _listActiveAllClientClockSql,
                ("limit", NpgsqlDbType.Integer, limit))
            : ClockedCommand(
                connection,
                _listActiveByUserDbClockSql,
                _listActiveByUserClientClockSql,
                ("userId", NpgsqlDbType.Text, userId),
                ("limit", NpgsqlDbType.Integer, limit));

        List<AuthSessionSummary> summaries = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            DateTimeOffset? revokedAt = await reader.IsDBNullAsync(5, cancellationToken)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken);

            summaries.Add(new AuthSessionSummary(
                reader.GetGuid(0),
                reader.GetString(1),
                await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken),
                await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken),
                await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken),
                revokedAt));
        }

        return summaries;
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _pruneExpiredDbClockSql,
            _pruneExpiredClientClockSql);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsDataSource)
        {
            await _dataSource.DisposeAsync();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_schemaEnsured)
        {
            return;
        }

        await PostgresAuthSchema.EnsureAsync(_dataSource, cancellationToken);
        _schemaEnsured = true;
    }

    private NpgsqlCommand ClockedCommand(
        NpgsqlConnection connection,
        string dbClockSql,
        string clientClockSql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = Command(connection, _useClientClock ? clientClockSql : dbClockSql, parameters);
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        return command;
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection,
        string sql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = new(sql, connection);
        try
        {
            foreach ((string name, NpgsqlDbType type, object value) in parameters)
            {
                command.Parameters.Add(name, type).Value = value;
            }

            return command;
        }
        catch
        {
            command.Dispose();
            throw;
        }
    }

    private static void ValidateSessionId(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID cannot be empty.", nameof(sessionId));
        }
    }

    private static void ValidateTicketBytes(byte[] ticketBytes)
    {
        ArgumentNullException.ThrowIfNull(ticketBytes);
        if (ticketBytes.Length == 0)
        {
            throw new ArgumentException("Ticket bytes cannot be empty.", nameof(ticketBytes));
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
