using Npgsql;

namespace Kern.Jobs.Scheduling;

internal static class PostgresScheduleSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182651);";

    private const string _createSchedulesTableSql = """
        CREATE TABLE IF NOT EXISTS kern_schedules (
            name text PRIMARY KEY,
            cron_expression text NOT NULL,
            time_zone text NOT NULL,
            job_type text NOT NULL,
            queue text NOT NULL,
            next_run_at timestamptz NULL,
            last_run_at timestamptz NULL,
            last_enqueued_job_id bigint NULL,
            updated_at timestamptz NOT NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createNextRunIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_schedules_next_run_at " +
        "ON kern_schedules (next_run_at) WHERE next_run_at IS NOT NULL;";

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_schedules') IS NOT NULL
            AND to_regclass('ix_kern_schedules_next_run_at') IS NOT NULL;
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

        await ExecuteAsync(_createSchedulesTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createNextRunIndexSql, connection, transaction, cancellationToken);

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
