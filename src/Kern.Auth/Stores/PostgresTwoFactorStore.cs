using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Auth.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresTwoFactorStore : ITwoFactorStore, IAsyncDisposable
{
    private const string _upsertPendingDbClockSql = """
        INSERT INTO kern_auth_totp (user_id, protected_secret, is_enabled, last_used_time_step, created_at, confirmed_at, updated_at)
        VALUES (@userId, @secret, false, NULL, now(), NULL, now())
        ON CONFLICT (user_id) DO UPDATE
            SET protected_secret = EXCLUDED.protected_secret,
                last_used_time_step = NULL,
                confirmed_at = NULL,
                updated_at = now()
            WHERE kern_auth_totp.is_enabled = false;
        """;

    private const string _upsertPendingClientClockSql = """
        INSERT INTO kern_auth_totp (user_id, protected_secret, is_enabled, last_used_time_step, created_at, confirmed_at, updated_at)
        VALUES (@userId, @secret, false, NULL, @now, NULL, @now)
        ON CONFLICT (user_id) DO UPDATE
            SET protected_secret = EXCLUDED.protected_secret,
                last_used_time_step = NULL,
                confirmed_at = NULL,
                updated_at = @now
            WHERE kern_auth_totp.is_enabled = false;
        """;

    private const string _selectTotpSql = """
        SELECT user_id, protected_secret, is_enabled, last_used_time_step, created_at, confirmed_at, updated_at
        FROM kern_auth_totp
        WHERE user_id = @userId;
        """;

    private const string _enableTotpDbClockSql = """
        UPDATE kern_auth_totp
        SET is_enabled = true,
            last_used_time_step = @step,
            confirmed_at = now(),
            updated_at = now()
        WHERE user_id = @userId AND is_enabled = false;
        """;

    private const string _enableTotpClientClockSql = """
        UPDATE kern_auth_totp
        SET is_enabled = true,
            last_used_time_step = @step,
            confirmed_at = @now,
            updated_at = @now
        WHERE user_id = @userId AND is_enabled = false;
        """;

    private const string _recordTimeStepDbClockSql = """
        UPDATE kern_auth_totp
        SET last_used_time_step = @step,
            updated_at = now()
        WHERE user_id = @userId
            AND is_enabled = true
            AND (last_used_time_step IS NULL OR last_used_time_step < @step);
        """;

    private const string _recordTimeStepClientClockSql = """
        UPDATE kern_auth_totp
        SET last_used_time_step = @step,
            updated_at = @now
        WHERE user_id = @userId
            AND is_enabled = true
            AND (last_used_time_step IS NULL OR last_used_time_step < @step);
        """;

    private const string _checkEnabledSql = """
        SELECT 1 FROM kern_auth_totp WHERE user_id = @userId AND is_enabled = true FOR UPDATE;
        """;

    private const string _deleteRecoveryCodesSql = """
        DELETE FROM kern_auth_recovery_codes WHERE user_id = @userId;
        """;

    private const string _insertRecoveryCodeDbClockSql = """
        INSERT INTO kern_auth_recovery_codes (id, user_id, code_hash, created_at, consumed_at)
        VALUES (@id, @userId, @hash, now(), NULL);
        """;

    private const string _insertRecoveryCodeClientClockSql = """
        INSERT INTO kern_auth_recovery_codes (id, user_id, code_hash, created_at, consumed_at)
        VALUES (@id, @userId, @hash, @now, NULL);
        """;

    private const string _consumeRecoveryCodeDbClockSql = """
        UPDATE kern_auth_recovery_codes
        SET consumed_at = now()
        WHERE user_id = @userId AND code_hash = @hash AND consumed_at IS NULL;
        """;

    private const string _consumeRecoveryCodeClientClockSql = """
        UPDATE kern_auth_recovery_codes
        SET consumed_at = @now
        WHERE user_id = @userId AND code_hash = @hash AND consumed_at IS NULL;
        """;

    private const string _countRemainingRecoveryCodesSql = """
        SELECT COUNT(*) FROM kern_auth_recovery_codes WHERE user_id = @userId AND consumed_at IS NULL;
        """;

    private const string _deleteTotpSql = """
        DELETE FROM kern_auth_totp WHERE user_id = @userId;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresTwoFactorStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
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

    public async Task UpsertPendingTotpAsync(
        string userId,
        string protectedSecret,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedSecret);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            transaction: null,
            _upsertPendingDbClockSql,
            _upsertPendingClientClockSql,
            ("userId", NpgsqlDbType.Text, userId),
            ("secret", NpgsqlDbType.Text, protectedSecret));

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected == 0)
        {
            throw new InvalidOperationException("Cannot overwrite an enabled TOTP factor.");
        }
    }

    public async Task<TotpRecord?> GetTotpAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_selectTotpSql, connection);
        command.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        long? lastStep = await reader.IsDBNullAsync(3, cancellationToken)
            ? null
            : reader.GetInt64(3);
        DateTimeOffset? confirmedAt = await reader.IsDBNullAsync(5, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken);

        return new TotpRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetBoolean(2),
            lastStep,
            await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken),
            confirmedAt,
            await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken));
    }

    public async Task<bool> EnableTotpAsync(
        string userId,
        long initialTimeStep,
        IReadOnlyList<string> recoveryCodeHashes,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        ValidateCodeHashes(recoveryCodeHashes);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (NpgsqlCommand enableCommand = ClockedCommand(
            connection,
            transaction,
            _enableTotpDbClockSql,
            _enableTotpClientClockSql,
            ("userId", NpgsqlDbType.Text, userId),
            ("step", NpgsqlDbType.Bigint, initialTimeStep)))
        {
            int updated = await enableCommand.ExecuteNonQueryAsync(cancellationToken);
            if (updated == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await ReplaceRecoveryCodesInTransactionAsync(connection, transaction, userId, recoveryCodeHashes, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> TryRecordTotpTimeStepAsync(
        string userId,
        long timeStep,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            transaction: null,
            _recordTimeStepDbClockSql,
            _recordTimeStepClientClockSql,
            ("userId", NpgsqlDbType.Text, userId),
            ("step", NpgsqlDbType.Bigint, timeStep));

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> ReplaceRecoveryCodesAsync(
        string userId,
        IReadOnlyList<string> recoveryCodeHashes,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        ValidateCodeHashes(recoveryCodeHashes);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (NpgsqlCommand checkCommand = new(_checkEnabledSql, connection, transaction))
        {
            checkCommand.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;
            if (await checkCommand.ExecuteScalarAsync(cancellationToken) is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await ReplaceRecoveryCodesInTransactionAsync(connection, transaction, userId, recoveryCodeHashes, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ConsumeRecoveryCodeAsync(
        string userId,
        string codeHash,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeHash);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            transaction: null,
            _consumeRecoveryCodeDbClockSql,
            _consumeRecoveryCodeClientClockSql,
            ("userId", NpgsqlDbType.Text, userId),
            ("hash", NpgsqlDbType.Text, codeHash));

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<int> CountRemainingRecoveryCodesAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_countRemainingRecoveryCodesSql, connection);
        command.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;

        long count = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        return (int)Math.Min(int.MaxValue, count);
    }

    public async Task<bool> DisableTotpAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        int deleted;
        await using (NpgsqlCommand deleteTotp = new(_deleteTotpSql, connection, transaction))
        {
            deleteTotp.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;
            deleted = await deleteTotp.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand deleteCodes = new(_deleteRecoveryCodesSql, connection, transaction))
        {
            deleteCodes.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;
            _ = await deleteCodes.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return deleted > 0;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _dataSource.DisposeAsync();
        }
    }

    private async Task ReplaceRecoveryCodesInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string userId,
        IReadOnlyList<string> recoveryCodeHashes,
        CancellationToken cancellationToken)
    {
        await using (NpgsqlCommand deleteCommand = new(_deleteRecoveryCodesSql, connection, transaction))
        {
            deleteCommand.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;
            _ = await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (string hash in recoveryCodeHashes)
        {
            await using NpgsqlCommand insertCommand = ClockedCommand(
                connection,
                transaction,
                _insertRecoveryCodeDbClockSql,
                _insertRecoveryCodeClientClockSql,
                ("id", NpgsqlDbType.Uuid, Guid.CreateVersion7()),
                ("userId", NpgsqlDbType.Text, userId),
                ("hash", NpgsqlDbType.Text, hash));
            _ = await insertCommand.ExecuteNonQueryAsync(cancellationToken);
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

    private NpgsqlCommand ClockedCommand(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string dbClockSql,
        string clientClockSql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = new(_useClientClock ? clientClockSql : dbClockSql, connection, transaction);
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

    private static void ValidateCodeHashes(IReadOnlyList<string> hashes)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        if (hashes.Count == 0)
        {
            throw new ArgumentException("At least one recovery code hash is required.", nameof(hashes));
        }

        foreach (string hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                throw new ArgumentException("Recovery code hash must not be blank.", nameof(hashes));
            }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
