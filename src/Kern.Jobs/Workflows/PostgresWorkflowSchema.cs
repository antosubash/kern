using Npgsql;

namespace Kern.Jobs.Workflows;

internal static class PostgresWorkflowSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182646);";

    private const string _createRunsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_workflow_runs (
            id uuid PRIMARY KEY,
            workflow_name text NOT NULL,
            queue text NOT NULL,
            input jsonb NOT NULL,
            status text NOT NULL CHECK (status IN ('pending','running','sleeping','waiting','completed','failed','cancelled')),
            version integer NOT NULL DEFAULT 0 CHECK (version >= 0),
            failure_count integer NOT NULL DEFAULT 0 CHECK (failure_count >= 0),
            max_attempts integer NOT NULL CHECK (max_attempts > 0),
            failure_type text NULL,
            failure_message text NULL,
            wake_at timestamptz NULL,
            lease_token uuid NULL,
            leased_by text NULL,
            lease_until timestamptz NULL,
            deduplication_key text NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL,
            completed_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createRunsDedupIndexSql =
        "CREATE UNIQUE INDEX IF NOT EXISTS ux_kern_workflow_runs_dedup " +
        "ON kern_workflow_runs (workflow_name, deduplication_key) WHERE deduplication_key IS NOT NULL;";

    private const string _createRunsStatusIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_workflow_runs_status_updated " +
        "ON kern_workflow_runs (status, updated_at DESC);";

    private const string _createStepsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_workflow_steps (
            run_id uuid NOT NULL REFERENCES kern_workflow_runs(id) ON DELETE CASCADE,
            sequence integer NOT NULL CHECK (sequence >= 0),
            step_key text NOT NULL,
            step_kind text NOT NULL CHECK (step_kind IN ('do','step','sleep','wait')),
            output jsonb NULL,
            completed_at timestamptz NOT NULL,
            PRIMARY KEY (run_id, sequence)
        );
        """;

    private const string _createTokensTableSql = """
        CREATE TABLE IF NOT EXISTS kern_workflow_tokens (
            token_id text PRIMARY KEY,
            run_id uuid NOT NULL REFERENCES kern_workflow_runs(id) ON DELETE CASCADE,
            sequence integer NOT NULL CHECK (sequence >= 0),
            step_key text NOT NULL,
            status text NOT NULL CHECK (status IN ('pending','resolved','expired','cancelled')),
            payload jsonb NULL,
            expires_at timestamptz NULL,
            created_at timestamptz NOT NULL,
            resolved_at timestamptz NULL
        );
        """;

    private const string _createTokensRunSeqIndexSql =
        "CREATE UNIQUE INDEX IF NOT EXISTS ux_kern_workflow_tokens_run_seq " +
        "ON kern_workflow_tokens (run_id, sequence);";

    private const string _createTokensRunIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_workflow_tokens_run " +
        "ON kern_workflow_tokens (run_id);";

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_workflow_runs') IS NOT NULL
            AND to_regclass('kern_workflow_steps') IS NOT NULL
            AND to_regclass('kern_workflow_tokens') IS NOT NULL
            AND to_regclass('ux_kern_workflow_runs_dedup') IS NOT NULL
            AND to_regclass('ix_kern_workflow_runs_status_updated') IS NOT NULL
            AND to_regclass('ux_kern_workflow_tokens_run_seq') IS NOT NULL
            AND to_regclass('ix_kern_workflow_tokens_run') IS NOT NULL;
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

        await ExecuteAsync(_createRunsTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createRunsDedupIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createRunsStatusIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createStepsTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createTokensTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createTokensRunSeqIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createTokensRunIndexSql, connection, transaction, cancellationToken);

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
