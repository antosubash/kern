using Npgsql;

namespace Kern.Data.Outbox;

internal static class PostgresOutboxSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182652);";

    private const string _createOutboxTableSql = """
        CREATE TABLE IF NOT EXISTS kern_outbox_messages (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            kind text NOT NULL,
            payload jsonb NOT NULL,
            dedup_key text NULL,
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            max_attempts integer NOT NULL CHECK (max_attempts > 0),
            available_at timestamptz NOT NULL,
            reserved_until timestamptz NULL,
            reserved_by text NULL,
            lease_token uuid NULL,
            dispatched_at timestamptz NULL,
            failed_at timestamptz NULL,
            last_error_type text NULL,
            last_error_message text NULL,
            created_at timestamptz NOT NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createClaimIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_outbox_claim " +
        "ON kern_outbox_messages (available_at, id) " +
        "WHERE dispatched_at IS NULL AND failed_at IS NULL;";

    private const string _createDedupIndexSql =
        "CREATE UNIQUE INDEX IF NOT EXISTS ux_kern_outbox_dedup " +
        "ON kern_outbox_messages (dedup_key) " +
        "WHERE dedup_key IS NOT NULL;";

    private const string _createDispatchedIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_outbox_dispatched_at " +
        "ON kern_outbox_messages (dispatched_at) " +
        "WHERE dispatched_at IS NOT NULL;";

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_outbox_messages') IS NOT NULL
            AND to_regclass('ix_kern_outbox_claim') IS NOT NULL
            AND to_regclass('ux_kern_outbox_dedup') IS NOT NULL
            AND to_regclass('ix_kern_outbox_dispatched_at') IS NOT NULL;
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

        await ExecuteAsync(_createOutboxTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createClaimIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createDedupIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createDispatchedIndexSql, connection, transaction, cancellationToken);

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
