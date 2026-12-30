using Npgsql;

namespace Kern.Data.Idempotency;

internal static class PostgresIdempotencySchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182655);";

    private const string _createTableSql = """
        CREATE TABLE IF NOT EXISTS kern_idempotency_keys (
            scope_hash text PRIMARY KEY,
            request_hash text NOT NULL,
            status smallint NOT NULL,
            owner_token uuid NOT NULL,
            status_code integer NULL,
            content_type text NULL,
            headers_json jsonb NULL,
            body bytea NULL,
            created_at timestamptz NOT NULL,
            completed_at timestamptz NULL,
            expires_at timestamptz NOT NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createExpiresAtIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_idempotency_keys_expires_at
        ON kern_idempotency_keys (expires_at);
        """;

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_idempotency_keys') IS NOT NULL
            AND to_regclass('ix_kern_idempotency_keys_expires_at') IS NOT NULL;
        """;

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);

        // Avoid DDL ShareLock deadlocks with concurrent DML once schema objects already exist.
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
        await ExecuteAsync(_createExpiresAtIndexSql, connection, transaction, cancellationToken);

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
