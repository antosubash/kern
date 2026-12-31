using Npgsql;

namespace Kern.Data.Maintenance;

internal static class PostgresMaintenanceSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182664);";

    private const string _createTableSql = """
        CREATE TABLE IF NOT EXISTS kern_maintenance_state (
            id integer PRIMARY KEY CHECK (id = 1),
            is_enabled boolean NOT NULL DEFAULT false,
            retry_after_seconds integer NOT NULL DEFAULT 60,
            message text NULL,
            bypass_secret_hash text NULL,
            pause_queue_workers boolean NOT NULL DEFAULT false,
            updated_at timestamptz NOT NULL DEFAULT now()
        );
        """;

    private const string _schemaExistsSql = """
        SELECT to_regclass('kern_maintenance_state') IS NOT NULL;
        """;

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);

        // Avoid DDL ShareLock contention once the schema object already exists.
        if (await SchemaExistsAsync(connection, transaction: null, cancellationToken))
        {
            return;
        }

        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Guard DDL with a transaction-scoped advisory lock so concurrent nodes cannot race.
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
