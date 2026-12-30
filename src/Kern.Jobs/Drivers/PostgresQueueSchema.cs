using Npgsql;

namespace Kern.Jobs.Drivers;

internal static class PostgresQueueSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182645);";

    private const string _createJobsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_jobs (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            queue text NOT NULL,
            job_type text NOT NULL,
            payload jsonb NOT NULL,
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            max_attempts integer NOT NULL CHECK (max_attempts > 0),
            available_at timestamptz NOT NULL,
            reserved_until timestamptz NULL,
            reserved_by text NULL,
            lease_token uuid NULL,
            deduplication_key text NULL,
            created_at timestamptz NOT NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createClaimIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_jobs_claim ON kern_jobs (queue, available_at, id) WHERE reserved_until IS NULL;";

    private const string _createReapIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_jobs_reap ON kern_jobs (reserved_until) WHERE reserved_until IS NOT NULL;";

    private const string _createDedupIndexSql =
        "CREATE UNIQUE INDEX IF NOT EXISTS ux_kern_jobs_dedup ON kern_jobs (queue, deduplication_key) WHERE deduplication_key IS NOT NULL;";

    private const string _createFailedJobsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_failed_jobs (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            queue text NOT NULL,
            job_type text NOT NULL,
            payload jsonb NOT NULL,
            exception_type text NOT NULL,
            exception_message text NOT NULL,
            attempts integer NOT NULL CHECK (attempts >= 0),
            failed_at timestamptz NOT NULL
        );
        """;

    private const string _createFailedJobsIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_failed_jobs_failed_at ON kern_failed_jobs (failed_at DESC);";

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Guard DDL with a transaction-scoped advisory lock so concurrent nodes cannot race.
        await using (NpgsqlCommand command = new(_advisoryLockSql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand command = new(_createJobsTableSql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand command = new(_createClaimIndexSql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand command = new(_createReapIndexSql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand command = new(_createDedupIndexSql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand command = new(_createFailedJobsTableSql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand command = new(_createFailedJobsIndexSql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
