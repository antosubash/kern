using Kern.Data;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Auth.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresPasskeyStore : IPasskeyStore, IAsyncDisposable
{
    private const string _upsertSql = """
        INSERT INTO kern_auth_passkeys (
            credential_id, user_id, public_key, name, sign_count, transports,
            is_user_verified, is_backup_eligible, is_backed_up,
            attestation_object, client_data_json, aaguid, created_at, last_used_at)
        VALUES (
            @credId, @userId, @pubKey, @name, @signCount, @transports,
            @uv, @be, @bu,
            @attObj, @clientData, @aaguid, @createdAt, NULL)
        ON CONFLICT (credential_id) DO UPDATE
            SET public_key = EXCLUDED.public_key,
                name = EXCLUDED.name,
                sign_count = EXCLUDED.sign_count,
                transports = EXCLUDED.transports,
                is_user_verified = EXCLUDED.is_user_verified,
                is_backup_eligible = EXCLUDED.is_backup_eligible,
                is_backed_up = EXCLUDED.is_backed_up,
                attestation_object = EXCLUDED.attestation_object,
                client_data_json = EXCLUDED.client_data_json,
                aaguid = EXCLUDED.aaguid
            WHERE kern_auth_passkeys.user_id = EXCLUDED.user_id;
        """;

    private const string _selectByUserSql = """
        SELECT credential_id, user_id, public_key, name, sign_count, transports,
               is_user_verified, is_backup_eligible, is_backed_up,
               attestation_object, client_data_json, aaguid, created_at, last_used_at
        FROM kern_auth_passkeys
        WHERE user_id = @userId
        ORDER BY created_at DESC;
        """;

    private const string _selectByCredentialIdSql = """
        SELECT credential_id, user_id, public_key, name, sign_count, transports,
               is_user_verified, is_backup_eligible, is_backed_up,
               attestation_object, client_data_json, aaguid, created_at, last_used_at
        FROM kern_auth_passkeys
        WHERE credential_id = @credId;
        """;

    private const string _selectByUserAndCredentialIdSql = """
        SELECT credential_id, user_id, public_key, name, sign_count, transports,
               is_user_verified, is_backup_eligible, is_backed_up,
               attestation_object, client_data_json, aaguid, created_at, last_used_at
        FROM kern_auth_passkeys
        WHERE user_id = @userId AND credential_id = @credId;
        """;

    private const string _updateSignCountDbClockSql = """
        UPDATE kern_auth_passkeys
        SET sign_count = @newSignCount,
            last_used_at = now()
        WHERE user_id = @userId
            AND credential_id = @credId
            AND ((sign_count = 0 AND @newSignCount = 0) OR @newSignCount > sign_count);
        """;

    private const string _updateSignCountClientClockSql = """
        UPDATE kern_auth_passkeys
        SET sign_count = @newSignCount,
            last_used_at = @now
        WHERE user_id = @userId
            AND credential_id = @credId
            AND ((sign_count = 0 AND @newSignCount = 0) OR @newSignCount > sign_count);
        """;

    private const string _deleteSql = """
        DELETE FROM kern_auth_passkeys WHERE user_id = @userId AND credential_id = @credId;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresPasskeyStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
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

    public async Task AddOrUpdateAsync(
        string userId,
        UserPasskeyInfo passkey,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentNullException.ThrowIfNull(passkey);
        KernPasskeyManager.ValidateCredentialId(passkey.CredentialId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_upsertSql, connection);
        command.Parameters.Add("credId", NpgsqlDbType.Bytea).Value = passkey.CredentialId;
        command.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;
        command.Parameters.Add("pubKey", NpgsqlDbType.Bytea).Value = passkey.PublicKey;
        command.Parameters.Add("name", NpgsqlDbType.Text).Value = (object?)passkey.Name ?? DBNull.Value;
        command.Parameters.Add("signCount", NpgsqlDbType.Bigint).Value = (long)passkey.SignCount;
        command.Parameters.Add("transports", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = passkey.Transports ?? [];
        command.Parameters.Add("uv", NpgsqlDbType.Boolean).Value = passkey.IsUserVerified;
        command.Parameters.Add("be", NpgsqlDbType.Boolean).Value = passkey.IsBackupEligible;
        command.Parameters.Add("bu", NpgsqlDbType.Boolean).Value = passkey.IsBackedUp;
        command.Parameters.Add("attObj", NpgsqlDbType.Bytea).Value = passkey.AttestationObject;
        command.Parameters.Add("clientData", NpgsqlDbType.Bytea).Value = passkey.ClientDataJson;
        command.Parameters.Add("aaguid", NpgsqlDbType.Bytea).Value = passkey.Aaguid ?? [];
        command.Parameters.Add("createdAt", NpgsqlDbType.TimestampTz).Value = passkey.CreatedAt.ToUniversalTime();

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected == 0)
        {
            throw new InvalidOperationException("A passkey with the same credential ID is already registered to another user.");
        }
    }

    public async Task<IReadOnlyList<UserPasskeyInfo>> GetByUserIdAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<StoredPasskey> stored = await QueryByUserAsync(userId, cancellationToken);
        return [.. stored.Select(static item => item.Info)];
    }

    public async Task<StoredPasskey?> FindByCredentialIdAsync(
        byte[] credentialId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernPasskeyManager.ValidateCredentialId(credentialId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_selectByCredentialIdSql, connection);
        command.Parameters.Add("credId", NpgsqlDbType.Bytea).Value = credentialId;

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? await ReadStoredPasskeyAsync(reader, cancellationToken)
            : null;
    }

    public async Task<UserPasskeyInfo?> FindAsync(
        string userId,
        byte[] credentialId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        KernPasskeyManager.ValidateCredentialId(credentialId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_selectByUserAndCredentialIdSql, connection);
        command.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;
        command.Parameters.Add("credId", NpgsqlDbType.Bytea).Value = credentialId;

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (await ReadStoredPasskeyAsync(reader, cancellationToken)).Info
            : null;
    }

    public async Task<IReadOnlyList<PasskeySummary>> ListSummariesAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<StoredPasskey> stored = await QueryByUserAsync(userId, cancellationToken);
        return [.. stored.Select(static item => KernPasskeyManager.ToSummary(item.Info, item.LastUsedAt))];
    }

    public async Task<bool> TryUpdateSignCountAsync(
        string userId,
        byte[] credentialId,
        uint newSignCount,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        KernPasskeyManager.ValidateCredentialId(credentialId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _updateSignCountClientClockSql : _updateSignCountDbClockSql,
            connection);
        command.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;
        command.Parameters.Add("credId", NpgsqlDbType.Bytea).Value = credentialId;
        command.Parameters.Add("newSignCount", NpgsqlDbType.Bigint).Value = (long)newSignCount;
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> RemoveAsync(
        string userId,
        byte[] credentialId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        KernPasskeyManager.ValidateCredentialId(credentialId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_deleteSql, connection);
        command.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;
        command.Parameters.Add("credId", NpgsqlDbType.Bytea).Value = credentialId;

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _dataSource.DisposeAsync();
        }
    }

    private async Task<IReadOnlyList<StoredPasskey>> QueryByUserAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        KernApiTokenManager.ValidateUserId(userId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_selectByUserSql, connection);
        command.Parameters.Add("userId", NpgsqlDbType.Text).Value = userId;

        List<StoredPasskey> results = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(await ReadStoredPasskeyAsync(reader, cancellationToken));
        }

        return results;
    }

    private static async Task<StoredPasskey> ReadStoredPasskeyAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        byte[] credentialId = await reader.GetFieldValueAsync<byte[]>(0, cancellationToken);
        string userId = reader.GetString(1);
        byte[] publicKey = await reader.GetFieldValueAsync<byte[]>(2, cancellationToken);
        string? name = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetString(3);
        uint signCount = checked((uint)reader.GetInt64(4));
        string[] transports = await reader.GetFieldValueAsync<string[]>(5, cancellationToken);
        bool isUserVerified = reader.GetBoolean(6);
        bool isBackupEligible = reader.GetBoolean(7);
        bool isBackedUp = reader.GetBoolean(8);
        byte[] attestationObject = await reader.GetFieldValueAsync<byte[]>(9, cancellationToken);
        byte[] clientDataJson = await reader.GetFieldValueAsync<byte[]>(10, cancellationToken);
        byte[] aaguid = await reader.GetFieldValueAsync<byte[]>(11, cancellationToken);
        DateTimeOffset createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(12, cancellationToken);
        DateTimeOffset? lastUsedAt = await reader.IsDBNullAsync(13, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(13, cancellationToken);

        UserPasskeyInfo info = new(
            credentialId,
            publicKey,
            createdAt,
            signCount,
            transports,
            isUserVerified,
            isBackupEligible,
            isBackedUp,
            attestationObject,
            clientDataJson)
        {
            Name = name,
            Aaguid = aaguid,
        };

        return new StoredPasskey(userId, info, lastUsedAt);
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
