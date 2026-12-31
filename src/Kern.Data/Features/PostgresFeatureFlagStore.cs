using Kern.Core.Features;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Features;

#pragma warning disable CA2100 // All SQL statements are compile-time const literals; all values are strictly parameterized.
/// <summary>
/// Multi-node <see cref="IFeatureFlagStore"/> backed by PostgreSQL (<c>kern_feature_flags</c>),
/// using the authoritative database <c>now()</c> clock in production (or <see cref="TimeProvider"/>
/// when <c>useClientClock</c> is enabled for tests).
/// </summary>
public sealed class PostgresFeatureFlagStore : IFeatureFlagStore, IAsyncDisposable, IDisposable
{
    private const string _listSql = """
        SELECT name, enabled, percentage, allowed_users, allowed_roles, description, updated_at
        FROM kern_feature_flags
        ORDER BY name ASC;
        """;

    private const string _getSql = """
        SELECT name, enabled, percentage, allowed_users, allowed_roles, description, updated_at
        FROM kern_feature_flags
        WHERE name = @name;
        """;

    private const string _upsertDbClockSql = """
        INSERT INTO kern_feature_flags (name, enabled, percentage, allowed_users, allowed_roles, description, updated_at)
        VALUES (@name, @enabled, @percentage, @allowedUsers, @allowedRoles, @description, now())
        ON CONFLICT (name) DO UPDATE
        SET enabled = EXCLUDED.enabled,
            percentage = EXCLUDED.percentage,
            allowed_users = EXCLUDED.allowed_users,
            allowed_roles = EXCLUDED.allowed_roles,
            description = EXCLUDED.description,
            updated_at = now();
        """;

    private const string _upsertClientClockSql = """
        INSERT INTO kern_feature_flags (name, enabled, percentage, allowed_users, allowed_roles, description, updated_at)
        VALUES (@name, @enabled, @percentage, @allowedUsers, @allowedRoles, @description, @updatedAt)
        ON CONFLICT (name) DO UPDATE
        SET enabled = EXCLUDED.enabled,
            percentage = EXCLUDED.percentage,
            allowed_users = EXCLUDED.allowed_users,
            allowed_roles = EXCLUDED.allowed_roles,
            description = EXCLUDED.description,
            updated_at = EXCLUDED.updated_at;
        """;

    private const string _deleteSql = """
        DELETE FROM kern_feature_flags
        WHERE name = @name;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private bool _schemaEnsured;

    public PostgresFeatureFlagStore(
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

            await PostgresFeatureFlagSchema.EnsureAsync(_dataSource, cancellationToken);
            Volatile.Write(ref _schemaEnsured, true);
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    public async Task<IReadOnlyList<FeatureFlagDefinition>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_listSql, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

        List<FeatureFlagDefinition> results = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadDefinition(reader));
        }

        return results;
    }

    public async Task<FeatureFlagDefinition?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        KernFeatureFlagValidation.ValidateName(name);
        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_getSql, connection);
        command.Parameters.Add(new NpgsqlParameter<string>("name", NpgsqlDbType.Text) { TypedValue = name });

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadDefinition(reader);
    }

    public async Task SetAsync(FeatureFlagDefinition definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        KernFeatureFlagValidation.ValidateDefinition(definition);
        await EnsureSchemaAsync(cancellationToken);

        FeatureFlagDefinition normalized = definition.Normalize();

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _upsertClientClockSql : _upsertDbClockSql,
            connection);

        command.Parameters.Add(new NpgsqlParameter<string>("name", NpgsqlDbType.Text) { TypedValue = normalized.Name });
        command.Parameters.Add(new NpgsqlParameter<bool>("enabled", NpgsqlDbType.Boolean) { TypedValue = normalized.Enabled });
        command.Parameters.Add(new NpgsqlParameter<int>("percentage", NpgsqlDbType.Integer) { TypedValue = normalized.Percentage });
        command.Parameters.Add(new NpgsqlParameter<string[]>("allowedUsers", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            TypedValue = [.. normalized.AllowedUsers],
        });
        command.Parameters.Add(new NpgsqlParameter<string[]>("allowedRoles", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            TypedValue = [.. normalized.AllowedRoles],
        });
        command.Parameters.Add(new NpgsqlParameter("description", NpgsqlDbType.Text)
        {
            Value = normalized.Description is null ? DBNull.Value : normalized.Description,
        });

        if (_useClientClock)
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("updatedAt", NpgsqlDbType.TimestampTz)
            {
                TypedValue = _timeProvider.GetUtcNow(),
            });
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        KernFeatureFlagValidation.ValidateName(name);
        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_deleteSql, connection);
        command.Parameters.Add(new NpgsqlParameter<string>("name", NpgsqlDbType.Text) { TypedValue = name });

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected > 0;
    }

    public void Dispose()
    {
        _schemaGate.Dispose();
        _dataSource.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _schemaGate.Dispose();
        await _dataSource.DisposeAsync();
    }

    private static FeatureFlagDefinition ReadDefinition(NpgsqlDataReader reader)
    {
        string name = reader.GetString(0);
        bool enabled = reader.GetBoolean(1);
        int percentage = reader.GetInt32(2);
        string[] allowedUsers = reader.GetFieldValue<string[]>(3);
        string[] allowedRoles = reader.GetFieldValue<string[]>(4);
        string? description = reader.IsDBNull(5) ? null : reader.GetString(5);
        DateTimeOffset updatedAt = reader.GetFieldValue<DateTimeOffset>(6);

        return new FeatureFlagDefinition(
            name,
            enabled,
            percentage,
            allowedUsers,
            allowedRoles,
            description,
            updatedAt);
    }
}
