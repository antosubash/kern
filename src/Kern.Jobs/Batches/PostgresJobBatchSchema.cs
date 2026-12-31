using Npgsql;

namespace Kern.Jobs.Batches;

internal static class PostgresJobBatchSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182654);";

    private const string _createBatchesTableSql = """
        CREATE TABLE IF NOT EXISTS kern_job_batches (
            id uuid PRIMARY KEY,
            name text NOT NULL,
            mode text NOT NULL CHECK (mode IN ('batch','chain')),
            status text NOT NULL CHECK (status IN ('pending','running','completed','failed','cancelled')),
            allow_failures boolean NOT NULL DEFAULT false,
            total_jobs integer NOT NULL CHECK (total_jobs >= 0),
            pending_jobs integer NOT NULL CHECK (pending_jobs >= 0),
            completed_jobs integer NOT NULL CHECK (completed_jobs >= 0),
            failed_jobs integer NOT NULL CHECK (failed_jobs >= 0),
            then_callback jsonb NULL,
            catch_callback jsonb NULL,
            finally_callback jsonb NULL,
            then_dispatched boolean NOT NULL DEFAULT false,
            catch_dispatched boolean NOT NULL DEFAULT false,
            finally_dispatched boolean NOT NULL DEFAULT false,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL,
            finished_at timestamptz NULL,
            cancelled_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createBatchesStatusIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_job_batches_status_created " +
        "ON kern_job_batches (status, created_at DESC);";

    private const string _createItemsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_job_batch_items (
            batch_id uuid NOT NULL REFERENCES kern_job_batches(id) ON DELETE CASCADE,
            sequence integer NOT NULL CHECK (sequence >= 0),
            queue text NOT NULL,
            job_type text NOT NULL,
            payload jsonb NOT NULL,
            max_attempts integer NOT NULL CHECK (max_attempts > 0),
            status text NOT NULL CHECK (status IN ('pending','dispatched','completed','failed','skipped')),
            queue_job_id bigint NULL,
            failure_type text NULL,
            failure_message text NULL,
            completed_at timestamptz NULL,
            PRIMARY KEY (batch_id, sequence)
        );
        """;

    private const string _createItemsStatusIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_job_batch_items_batch_status " +
        "ON kern_job_batch_items (batch_id, status, sequence);";

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_job_batches') IS NOT NULL
            AND to_regclass('ix_kern_job_batches_status_created') IS NOT NULL
            AND to_regclass('kern_job_batch_items') IS NOT NULL
            AND to_regclass('ix_kern_job_batch_items_batch_status') IS NOT NULL;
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

        await ExecuteAsync(_createBatchesTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createBatchesStatusIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createItemsTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createItemsStatusIndexSql, connection, transaction, cancellationToken);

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
