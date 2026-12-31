using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Auth.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresAuthTokenStore : IAuthTokenStore, IAsyncDisposable
{
    private const string _insertTokenDbClockSql = """
        INSERT INTO kern_auth_tokens (id, token_hash, user_id, purpose, created_at, expires_at, consumed_at)
        VALUES (@id, @hash, @userId, @purpose, now(), @expires, NULL)
        RETURNING id, user_id, purpose, created_at, expires_at, consumed_at;
        """;

    private const string _insertTokenClientClockSql = """
        INSERT INTO kern_auth_tokens (id, token_hash, user_id, purpose, created_at, expires_at, consumed_at)
        VALUES (@id, @hash, @userId, @purpose, @now, @expires, NULL)
        RETURNING id, user_id, purpose, created_at, expires_at, consumed_at;
        """;

    private const string _consumeByHashDbClockSql = """
        UPDATE kern_auth_tokens
        SET consumed_at = now()
        WHERE token_hash = @hash
            AND purpose = @purpose
            AND consumed_at IS NULL
            AND expires_at > now()
        RETURNING id, user_id, purpose, created_at, expires_at, consumed_at;
        """;

    private const string _consumeByHashClientClockSql = """
        UPDATE kern_auth_tokens
        SET consumed_at = @now
        WHERE token_hash = @hash
            AND purpose = @purpose
            AND consumed_at IS NULL
            AND expires_at > @now
        RETURNING id, user_id, purpose, created_at, expires_at, consumed_at;
        """;

    private const string _revokeActiveForUserDbClockSql = """
        UPDATE kern_auth_tokens
        SET consumed_at = now()
        WHERE user_id = @userId
            AND purpose = @purpose
            AND consumed_at IS NULL
            AND expires_at > now();
        """;

    private const string _revokeActiveForUserClientClockSql = """
        UPDATE kern_auth_tokens
        SET consumed_at = @now
        WHERE user_id = @userId
            AND purpose = @purpose
            AND consumed_at IS NULL
            AND expires_at > @now;
        """;

    private const string _pruneExpiredDbClockSql = """
        DELETE FROM kern_auth_tokens
        WHERE consumed_at IS NOT NULL OR expires_at <= now();
        """;

    private const string _pruneExpiredClientClockSql = """
        DELETE FROM kern_auth_tokens
        WHERE consumed_at IS NOT NULL OR expires_at <= @now;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly bool _ownsDataSource;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresAuthTokenStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(KernDataExtensions.ApplyDefaultPerformanceSettings(connectionString));
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _ownsDataSource = true;
    }

    internal PostgresAuthTokenStore(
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

    public async Task<AuthTokenRecord> CreateAsync(
        Guid tokenId,
        string tokenHash,
        string userId,
        string purpose,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (tokenId == Guid.Empty)
        {
            throw new ArgumentException("Token ID must not be empty.", nameof(tokenId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        KernApiTokenManager.ValidateUserId(userId);
        KernAuthTokenManager.ValidatePurpose(purpose);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _insertTokenDbClockSql,
            _insertTokenClientClockSql,
            ("id", NpgsqlDbType.Uuid, tokenId),
            ("hash", NpgsqlDbType.Text, tokenHash),
            ("userId", NpgsqlDbType.Text, userId),
            ("purpose", NpgsqlDbType.Text, purpose),
            ("expires", NpgsqlDbType.TimestampTz, expiresAt.ToUniversalTime()));

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Failed to read newly inserted auth token row.");
        }

        return await ReadRecordAsync(reader, cancellationToken);
    }

    public async Task<AuthTokenRecord?> ConsumeByHashAsync(
        string tokenHash,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        KernAuthTokenManager.ValidatePurpose(purpose);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _consumeByHashDbClockSql,
            _consumeByHashClientClockSql,
            ("hash", NpgsqlDbType.Text, tokenHash),
            ("purpose", NpgsqlDbType.Text, purpose));

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return await ReadRecordAsync(reader, cancellationToken);
    }

    public async Task<int> RevokeActiveForUserAsync(
        string userId,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        KernAuthTokenManager.ValidatePurpose(purpose);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _revokeActiveForUserDbClockSql,
            _revokeActiveForUserClientClockSql,
            ("userId", NpgsqlDbType.Text, userId),
            ("purpose", NpgsqlDbType.Text, purpose));

        return await command.ExecuteNonQueryAsync(cancellationToken);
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

    private static async Task<AuthTokenRecord> ReadRecordAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        DateTimeOffset createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken);
        DateTimeOffset expiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken);
        DateTimeOffset? consumedAt = await reader.IsDBNullAsync(5, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken);

        return new AuthTokenRecord(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            createdAt,
            expiresAt,
            consumedAt);
    }

    private NpgsqlCommand ClockedCommand(
        NpgsqlConnection connection,
        string dbClockSql,
        string clientClockSql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = new(_useClientClock ? clientClockSql : dbClockSql, connection);
        try
        {
            foreach ((string name, NpgsqlDbType type, object value) in parameters)
            {
                command.Parameters.Add(name, type).Value = value;
            }

            if (_useClientClock)
            {
                command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
            }

            return command;
        }
        catch
        {
            command.Dispose();
            throw;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
