using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Auth.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresApiTokenStore : IApiTokenStore, IAsyncDisposable
{
    private const string _insertTokenDbClockSql = """
        INSERT INTO kern_api_tokens (id, token_hash, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at)
        VALUES (@id, @hash, @userId, @name, @scopes, now(), NULL, @expires, NULL)
        RETURNING id, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at;
        """;

    private const string _insertTokenClientClockSql = """
        INSERT INTO kern_api_tokens (id, token_hash, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at)
        VALUES (@id, @hash, @userId, @name, @scopes, @now, NULL, @expires, NULL)
        RETURNING id, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at;
        """;

    private const string _selectActiveByHashDbClockSql = """
        SELECT id, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at,
               (last_used_at IS NULL OR last_used_at <= now() - interval '60 seconds') AS should_touch
        FROM kern_api_tokens
        WHERE token_hash = @hash
            AND revoked_at IS NULL
            AND (expires_at IS NULL OR expires_at > now());
        """;

    private const string _touchLastUsedDbClockSql = """
        UPDATE kern_api_tokens
        SET last_used_at = now()
        WHERE id = @id
            AND revoked_at IS NULL
            AND (expires_at IS NULL OR expires_at > now())
            AND (last_used_at IS NULL OR last_used_at <= now() - interval '60 seconds')
        RETURNING last_used_at;
        """;

    private const string _validateAndTouchClientClockSql = """
        UPDATE kern_api_tokens
        SET last_used_at = @now
        WHERE token_hash = @hash
            AND revoked_at IS NULL
            AND (expires_at IS NULL OR expires_at > @now)
        RETURNING id, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at;
        """;

    private const string _revokeByIdDbClockSql = """
        UPDATE kern_api_tokens
        SET revoked_at = now()
        WHERE id = @id AND revoked_at IS NULL;
        """;

    private const string _revokeByIdClientClockSql = """
        UPDATE kern_api_tokens
        SET revoked_at = @now
        WHERE id = @id AND revoked_at IS NULL;
        """;

    private const string _revokeAllForUserDbClockSql = """
        UPDATE kern_api_tokens
        SET revoked_at = now()
        WHERE user_id = @userId
            AND revoked_at IS NULL
            AND (expires_at IS NULL OR expires_at > now());
        """;

    private const string _revokeAllForUserClientClockSql = """
        UPDATE kern_api_tokens
        SET revoked_at = @now
        WHERE user_id = @userId
            AND revoked_at IS NULL
            AND (expires_at IS NULL OR expires_at > @now);
        """;

    private const string _listActiveAllDbClockSql = """
        SELECT id, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at
        FROM kern_api_tokens
        WHERE revoked_at IS NULL AND (expires_at IS NULL OR expires_at > now())
        ORDER BY created_at DESC, id ASC
        LIMIT @limit;
        """;

    private const string _listActiveAllClientClockSql = """
        SELECT id, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at
        FROM kern_api_tokens
        WHERE revoked_at IS NULL AND (expires_at IS NULL OR expires_at > @now)
        ORDER BY created_at DESC, id ASC
        LIMIT @limit;
        """;

    private const string _listActiveByUserDbClockSql = """
        SELECT id, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at
        FROM kern_api_tokens
        WHERE revoked_at IS NULL AND (expires_at IS NULL OR expires_at > now()) AND user_id = @userId
        ORDER BY created_at DESC, id ASC
        LIMIT @limit;
        """;

    private const string _listActiveByUserClientClockSql = """
        SELECT id, user_id, name, scopes, created_at, last_used_at, expires_at, revoked_at
        FROM kern_api_tokens
        WHERE revoked_at IS NULL AND (expires_at IS NULL OR expires_at > @now) AND user_id = @userId
        ORDER BY created_at DESC, id ASC
        LIMIT @limit;
        """;

    private const string _pruneExpiredDbClockSql = """
        DELETE FROM kern_api_tokens
        WHERE revoked_at IS NOT NULL OR (expires_at IS NOT NULL AND expires_at <= now());
        """;

    private const string _pruneExpiredClientClockSql = """
        DELETE FROM kern_api_tokens
        WHERE revoked_at IS NOT NULL OR (expires_at IS NOT NULL AND expires_at <= @now);
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly bool _ownsDataSource;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresApiTokenStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(KernDataExtensions.ApplyDefaultPerformanceSettings(connectionString));
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _ownsDataSource = true;
    }

    internal PostgresApiTokenStore(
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

    public async Task<ApiTokenSummary> CreateAsync(
        Guid tokenId,
        string tokenHash,
        string userId,
        string name,
        IReadOnlyList<string> scopes,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateTokenId(tokenId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        KernApiTokenManager.ValidateUserId(userId);
        string normalizedName = KernApiTokenManager.ValidateAndNormalizeName(name);
        ArgumentNullException.ThrowIfNull(scopes);
        string[] normalizedScopes = [.. KernApiTokenManager.ValidateAndNormalizeScopes(scopes)];
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _insertTokenDbClockSql,
            _insertTokenClientClockSql,
            ("id", NpgsqlDbType.Uuid, tokenId),
            ("hash", NpgsqlDbType.Text, tokenHash),
            ("userId", NpgsqlDbType.Text, userId),
            ("name", NpgsqlDbType.Text, normalizedName),
            ("scopes", NpgsqlDbType.Array | NpgsqlDbType.Text, normalizedScopes),
            ("expires", NpgsqlDbType.TimestampTz, expiresAt is null ? DBNull.Value : expiresAt.Value.ToUniversalTime()));

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Failed to read newly inserted API token row.");
        }

        return ReadSummary(reader);
    }

    public async Task<ApiTokenSummary?> ValidateAndTouchByHashAsync(
        string tokenHash,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);

        if (_useClientClock)
        {
            await using NpgsqlCommand clientCommand = ClockedCommand(
                connection,
                _validateAndTouchClientClockSql,
                _validateAndTouchClientClockSql,
                ("hash", NpgsqlDbType.Text, tokenHash));

            await using NpgsqlDataReader clientReader = await clientCommand.ExecuteReaderAsync(
                System.Data.CommandBehavior.SingleRow,
                cancellationToken);
            if (!await clientReader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return ReadSummary(clientReader);
        }

        ApiTokenSummary summary;
        bool shouldTouch;

        await using (NpgsqlCommand selectCommand = Command(
            connection,
            _selectActiveByHashDbClockSql,
            ("hash", NpgsqlDbType.Text, tokenHash)))
        {
            await using NpgsqlDataReader reader = await selectCommand.ExecuteReaderAsync(
                System.Data.CommandBehavior.SingleRow,
                cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            summary = ReadSummary(reader);
            shouldTouch = reader.GetBoolean(8);
        }

        if (shouldTouch)
        {
            await using NpgsqlCommand touchCommand = Command(
                connection,
                _touchLastUsedDbClockSql,
                ("id", NpgsqlDbType.Uuid, summary.TokenId));

            object? touchedAt = await touchCommand.ExecuteScalarAsync(cancellationToken);
            if (touchedAt is DateTimeOffset updatedLastUsedAt)
            {
                summary = summary with { LastUsedAt = updatedLastUsedAt };
            }
        }

        return summary;
    }

    public async Task<bool> RevokeByIdAsync(
        Guid tokenId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateTokenId(tokenId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _revokeByIdDbClockSql,
            _revokeByIdClientClockSql,
            ("id", NpgsqlDbType.Uuid, tokenId));

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected > 0;
    }

    public async Task<int> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _revokeAllForUserDbClockSql,
            _revokeAllForUserClientClockSql,
            ("userId", NpgsqlDbType.Text, userId));

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ApiTokenSummary>> ListActiveAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (userId is not null)
        {
            KernApiTokenManager.ValidateUserId(userId);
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

        List<ApiTokenSummary> summaries = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            summaries.Add(ReadSummary(reader));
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

    private static ApiTokenSummary ReadSummary(NpgsqlDataReader reader)
    {
        string[] scopes = reader.GetFieldValue<string[]>(3);
        DateTimeOffset createdAt = reader.GetFieldValue<DateTimeOffset>(4);
        DateTimeOffset? lastUsedAt = reader.IsDBNull(5)
            ? null
            : reader.GetFieldValue<DateTimeOffset>(5);
        DateTimeOffset? expiresAt = reader.IsDBNull(6)
            ? null
            : reader.GetFieldValue<DateTimeOffset>(6);
        DateTimeOffset? revokedAt = reader.IsDBNull(7)
            ? null
            : reader.GetFieldValue<DateTimeOffset>(7);

        return new ApiTokenSummary(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            scopes,
            createdAt,
            lastUsedAt,
            expiresAt,
            revokedAt);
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

    private static void ValidateTokenId(Guid tokenId)
    {
        if (tokenId == Guid.Empty)
        {
            throw new ArgumentException("Token ID cannot be empty.", nameof(tokenId));
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
