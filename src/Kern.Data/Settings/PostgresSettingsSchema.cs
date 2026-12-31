using Npgsql;

namespace Kern.Data.Settings;

internal static class PostgresSettingsSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182661);";

    private const string _createTableSql = """
        CREATE TABLE IF NOT EXISTS kern_settings (
            key text NOT NULL,
            scope text NOT NULL CHECK (scope IN ('global', 'user')),
            scope_id text NOT NULL,
            value_json text NOT NULL,
            is_encrypted boolean NOT NULL DEFAULT false,
            version bigint NOT NULL DEFAULT 1 CHECK (version >= 1),
            updated_at timestamptz NOT NULL,
            updated_by_hash text NULL,
            PRIMARY KEY (key, scope, scope_id)
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        CREATE INDEX IF NOT EXISTS ix_kern_settings_scope ON kern_settings (scope, scope_id);
        """;

    private const string _schemaExistsSql = """
        SELECT to_regclass('kern_settings') IS NOT NULL;
        """;

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);

        // Lock-free fast-path avoids ShareLock contention once schema objects exist.
        if (await SchemaExistsAsync(connection, transaction: null, cancellationToken))
        {
            return;
        }

        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(_advisoryLockSql, connection, transaction, cancellationToken);
        if (await SchemaExistsAsync(connection, transaction, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        await ExecuteAsync(_createTableSql, connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<bool> SchemaExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(_schemaExistsSql, connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task ExecuteAsync(
        string sql,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // Every caller passes a compile-time const DDL literal with zero user input.
        await using NpgsqlCommand command = new(sql, connection, transaction);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
