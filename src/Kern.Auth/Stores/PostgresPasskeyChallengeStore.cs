using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Auth.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresPasskeyChallengeStore : IPasskeyChallengeStore, IAsyncDisposable
{
    private const string _insertDbClockSql = """
        INSERT INTO kern_auth_passkey_challenges (id, challenge_hash, purpose, user_id, state_json, created_at, expires_at, consumed_at)
        VALUES (@id, @hash, @purpose, @userId, @stateJson, now(), @expires, NULL);
        """;

    private const string _insertClientClockSql = """
        INSERT INTO kern_auth_passkey_challenges (id, challenge_hash, purpose, user_id, state_json, created_at, expires_at, consumed_at)
        VALUES (@id, @hash, @purpose, @userId, @stateJson, @now, @expires, NULL);
        """;

    private const string _consumeDbClockSql = """
        UPDATE kern_auth_passkey_challenges
        SET consumed_at = now()
        WHERE challenge_hash = @hash
            AND purpose = @purpose
            AND consumed_at IS NULL
            AND expires_at > now()
            AND (user_id IS NULL OR user_id = @expectedUserId)
        RETURNING id, purpose, user_id, state_json, created_at, expires_at, consumed_at;
        """;

    private const string _consumeClientClockSql = """
        UPDATE kern_auth_passkey_challenges
        SET consumed_at = @now
        WHERE challenge_hash = @hash
            AND purpose = @purpose
            AND consumed_at IS NULL
            AND expires_at > @now
            AND (user_id IS NULL OR user_id = @expectedUserId)
        RETURNING id, purpose, user_id, state_json, created_at, expires_at, consumed_at;
        """;

    private const string _pruneDbClockSql = """
        DELETE FROM kern_auth_passkey_challenges
        WHERE consumed_at IS NOT NULL OR expires_at <= now();
        """;

    private const string _pruneClientClockSql = """
        DELETE FROM kern_auth_passkey_challenges
        WHERE consumed_at IS NOT NULL OR expires_at <= @now;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresPasskeyChallengeStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);
    }

    public async Task CreateAsync(
        Guid challengeId,
        string challengeHash,
        string purpose,
        string? userId,
        string stateJson,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (challengeId == Guid.Empty)
        {
            throw new ArgumentException("Challenge ID must not be empty.", nameof(challengeId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(challengeHash);
        KernPasskeyManager.ValidatePurpose(purpose);
        if (userId is not null)
        {
            KernApiTokenManager.ValidateUserId(userId);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(stateJson);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _insertClientClockSql : _insertDbClockSql,
            connection);
        command.Parameters.Add("id", NpgsqlDbType.Uuid).Value = challengeId;
        command.Parameters.Add("hash", NpgsqlDbType.Text).Value = challengeHash;
        command.Parameters.Add("purpose", NpgsqlDbType.Text).Value = purpose;
        command.Parameters.Add("userId", NpgsqlDbType.Text).Value = (object?)userId ?? DBNull.Value;
        command.Parameters.Add("stateJson", NpgsqlDbType.Text).Value = stateJson;
        command.Parameters.Add("expires", NpgsqlDbType.TimestampTz).Value = expiresAt.ToUniversalTime();
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PasskeyChallengeRecord?> ConsumeAsync(
        string challengeHash,
        string purpose,
        string? expectedUserId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(challengeHash);
        KernPasskeyManager.ValidatePurpose(purpose);
        if (expectedUserId is not null)
        {
            KernApiTokenManager.ValidateUserId(expectedUserId);
        }

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _consumeClientClockSql : _consumeDbClockSql,
            connection);
        command.Parameters.Add("hash", NpgsqlDbType.Text).Value = challengeHash;
        command.Parameters.Add("purpose", NpgsqlDbType.Text).Value = purpose;
        command.Parameters.Add("expectedUserId", NpgsqlDbType.Text).Value = (object?)expectedUserId ?? DBNull.Value;
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? userId = await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2);
        DateTimeOffset? consumedAt = await reader.IsDBNullAsync(6, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken);

        return new PasskeyChallengeRecord(
            reader.GetGuid(0),
            reader.GetString(1),
            userId,
            reader.GetString(3),
            await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken),
            await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken),
            consumedAt);
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _pruneClientClockSql : _pruneDbClockSql,
            connection);
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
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

        await PostgresMfaSchema.EnsureAsync(_dataSource, cancellationToken);
        _schemaEnsured = true;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
