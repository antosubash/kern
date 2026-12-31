using Kern.Core.Settings;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Settings;

#pragma warning disable CA2100 // All SQL statements are compile-time const literals; all values are strictly parameterized.
/// <summary>
/// Multi-node <see cref="ISettingStore"/> backed by PostgreSQL (<c>kern_settings</c>) with
/// atomic optimistic concurrency (<c>version</c> CAS) and authoritative database <c>now()</c> clock.
/// </summary>
public sealed class PostgresSettingStore : ISettingStore, IAsyncDisposable, IDisposable
{
    private const string _getSql = """
        SELECT key, scope, scope_id, value_json, is_encrypted, version, updated_at, updated_by_hash
        FROM kern_settings
        WHERE key = @key AND scope = @scope AND scope_id = @scopeId;
        """;

    private const string _listBaseSql = """
        SELECT key, scope, scope_id, value_json, is_encrypted, version, updated_at, updated_by_hash
        FROM kern_settings
        WHERE (@scope IS NULL OR scope = @scope)
          AND (@scopeId IS NULL OR scope_id = @scopeId)
        ORDER BY key ASC, scope ASC, scope_id ASC;
        """;

    private const string _upsertUnconditionalDbClockSql = """
        INSERT INTO kern_settings (key, scope, scope_id, value_json, is_encrypted, version, updated_at, updated_by_hash)
        VALUES (@key, @scope, @scopeId, @valueJson, @isEncrypted, 1, now(), @updatedByHash)
        ON CONFLICT (key, scope, scope_id) DO UPDATE
        SET value_json = EXCLUDED.value_json,
            is_encrypted = EXCLUDED.is_encrypted,
            version = kern_settings.version + 1,
            updated_at = now(),
            updated_by_hash = EXCLUDED.updated_by_hash
        RETURNING version;
        """;

    private const string _upsertUnconditionalClientClockSql = """
        INSERT INTO kern_settings (key, scope, scope_id, value_json, is_encrypted, version, updated_at, updated_by_hash)
        VALUES (@key, @scope, @scopeId, @valueJson, @isEncrypted, 1, @updatedAt, @updatedByHash)
        ON CONFLICT (key, scope, scope_id) DO UPDATE
        SET value_json = EXCLUDED.value_json,
            is_encrypted = EXCLUDED.is_encrypted,
            version = kern_settings.version + 1,
            updated_at = EXCLUDED.updated_at,
            updated_by_hash = EXCLUDED.updated_by_hash
        RETURNING version;
        """;

    private const string _insertIfAbsentDbClockSql = """
        INSERT INTO kern_settings (key, scope, scope_id, value_json, is_encrypted, version, updated_at, updated_by_hash)
        VALUES (@key, @scope, @scopeId, @valueJson, @isEncrypted, 1, now(), @updatedByHash)
        ON CONFLICT (key, scope, scope_id) DO NOTHING
        RETURNING version;
        """;

    private const string _insertIfAbsentClientClockSql = """
        INSERT INTO kern_settings (key, scope, scope_id, value_json, is_encrypted, version, updated_at, updated_by_hash)
        VALUES (@key, @scope, @scopeId, @valueJson, @isEncrypted, 1, @updatedAt, @updatedByHash)
        ON CONFLICT (key, scope, scope_id) DO NOTHING
        RETURNING version;
        """;

    private const string _updateCasDbClockSql = """
        UPDATE kern_settings
        SET value_json = @valueJson,
            is_encrypted = @isEncrypted,
            version = version + 1,
            updated_at = now(),
            updated_by_hash = @updatedByHash
        WHERE key = @key AND scope = @scope AND scope_id = @scopeId AND version = @expectedVersion
        RETURNING version;
        """;

    private const string _updateCasClientClockSql = """
        UPDATE kern_settings
        SET value_json = @valueJson,
            is_encrypted = @isEncrypted,
            version = version + 1,
            updated_at = @updatedAt,
            updated_by_hash = @updatedByHash
        WHERE key = @key AND scope = @scope AND scope_id = @scopeId AND version = @expectedVersion
        RETURNING version;
        """;

    private const string _selectVersionSql = """
        SELECT version
        FROM kern_settings
        WHERE key = @key AND scope = @scope AND scope_id = @scopeId;
        """;

    private const string _deleteSql = """
        DELETE FROM kern_settings
        WHERE key = @key AND scope = @scope AND scope_id = @scopeId;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private bool _schemaEnsured;

    public PostgresSettingStore(
        string connectionString,
        TimeProvider? timeProvider = null,
        bool useClientClock = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _useClientClock = useClientClock;
    }

    public string DriverName => "postgres";

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _schemaEnsured))
        {
            return;
        }

        await _schemaGate.WaitAsync(cancellationToken);
        try
        {
            if (_schemaEnsured)
            {
                return;
            }

            await PostgresSettingsSchema.EnsureAsync(_dataSource, cancellationToken);
            Volatile.Write(ref _schemaEnsured, true);
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    public async Task<SettingRecord?> GetAsync(
        string key,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken = default)
    {
        KernSettingsValidation.ValidateKey(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(scope, scopeId, nameof(scopeId));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(_getSql, connection);
        cmd.Parameters.AddWithValue("key", key);
        cmd.Parameters.AddWithValue("scope", FormatScope(scope));
        cmd.Parameters.AddWithValue("scopeId", scopeId);

        await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return await ReadRecordAsync(reader, cancellationToken);
    }

    public async Task<IReadOnlyList<SettingRecord>> ListAsync(
        SettingScope? scope = null,
        string? scopeId = null,
        CancellationToken cancellationToken = default)
    {
        if (scope.HasValue && scopeId is not null)
        {
            KernSettingsValidation.ValidateScopeId(scope.Value, scopeId, nameof(scopeId));
        }

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(_listBaseSql, connection);
        cmd.Parameters.Add("scope", NpgsqlDbType.Text).Value = scope.HasValue ? FormatScope(scope.Value) : DBNull.Value;
        cmd.Parameters.Add("scopeId", NpgsqlDbType.Text).Value = (object?)scopeId ?? DBNull.Value;

        List<SettingRecord> records = [];
        await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(await ReadRecordAsync(reader, cancellationToken));
        }

        return records;
    }

    public async Task<SettingWriteResult> SetAsync(
        string key,
        SettingScope scope,
        string scopeId,
        string valueJson,
        bool isEncrypted,
        long? expectedVersion = null,
        string? updatedByHash = null,
        CancellationToken cancellationToken = default)
    {
        KernSettingsValidation.ValidateKey(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(scope, scopeId, nameof(scopeId));

        if (!KernSettingsValidation.TryValidateValueJson(valueJson, out string? sizeError))
        {
            throw new ArgumentException(sizeError, nameof(valueJson));
        }

        if (expectedVersion is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedVersion), expectedVersion, "Expected version must be non-negative.");
        }

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);

        string scopeStr = FormatScope(scope);
        string sql = expectedVersion switch
        {
            null => _useClientClock ? _upsertUnconditionalClientClockSql : _upsertUnconditionalDbClockSql,
            0 => _useClientClock ? _insertIfAbsentClientClockSql : _insertIfAbsentDbClockSql,
            _ => _useClientClock ? _updateCasClientClockSql : _updateCasDbClockSql,
        };

        await using NpgsqlCommand cmd = new(sql, connection);
        cmd.Parameters.AddWithValue("key", key);
        cmd.Parameters.AddWithValue("scope", scopeStr);
        cmd.Parameters.AddWithValue("scopeId", scopeId);
        cmd.Parameters.AddWithValue("valueJson", valueJson);
        cmd.Parameters.AddWithValue("isEncrypted", isEncrypted);
        cmd.Parameters.Add("updatedByHash", NpgsqlDbType.Text).Value = (object?)updatedByHash ?? DBNull.Value;
        if (_useClientClock)
        {
            cmd.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow();
        }

        if (expectedVersion is > 0)
        {
            cmd.Parameters.AddWithValue("expectedVersion", expectedVersion.Value);
        }

        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken);
        if (scalar is long newVersion)
        {
            return new SettingWriteResult(SettingWriteStatus.Saved, newVersion);
        }

        // CAS mismatch: fetch current version to return an accurate conflict response.
        long currentVersion = 0;
        await using (NpgsqlCommand versionCmd = new(_selectVersionSql, connection))
        {
            versionCmd.Parameters.AddWithValue("key", key);
            versionCmd.Parameters.AddWithValue("scope", scopeStr);
            versionCmd.Parameters.AddWithValue("scopeId", scopeId);
            if (await versionCmd.ExecuteScalarAsync(cancellationToken) is long foundVersion)
            {
                currentVersion = foundVersion;
            }
        }

        return new SettingWriteResult(
            SettingWriteStatus.Conflict,
            currentVersion,
            "Setting was modified concurrently.");
    }

    public async Task<bool> DeleteAsync(
        string key,
        SettingScope scope,
        string scopeId,
        CancellationToken cancellationToken = default)
    {
        KernSettingsValidation.ValidateKey(key, nameof(key));
        KernSettingsValidation.ValidateScopeId(scope, scopeId, nameof(scopeId));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(_deleteSql, connection);
        cmd.Parameters.AddWithValue("key", key);
        cmd.Parameters.AddWithValue("scope", FormatScope(scope));
        cmd.Parameters.AddWithValue("scopeId", scopeId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async ValueTask DisposeAsync()
    {
        _schemaGate.Dispose();
        await _dataSource.DisposeAsync();
    }

    public void Dispose()
    {
        _schemaGate.Dispose();
        _dataSource.Dispose();
    }

    private static string FormatScope(SettingScope scope) =>
        scope == SettingScope.Global ? "global" : "user";

    private static async Task<SettingRecord> ReadRecordAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        SettingScope scope = string.Equals(reader.GetString(1), "user", StringComparison.Ordinal)
            ? SettingScope.User
            : SettingScope.Global;
        DateTimeOffset updatedAt = await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken);
        string? updatedByHash = await reader.IsDBNullAsync(7, cancellationToken) ? null : reader.GetString(7);

        return new SettingRecord(
            reader.GetString(0),
            scope,
            reader.GetString(2),
            reader.GetString(3),
            reader.GetBoolean(4),
            reader.GetInt64(5),
            updatedAt,
            updatedByHash);
    }
}
#pragma warning restore CA2100
