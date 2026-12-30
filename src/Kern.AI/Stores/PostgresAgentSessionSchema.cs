using Npgsql;

namespace Kern.AI.Stores;

internal static class PostgresAgentSessionSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182647);";

    private const string _createSessionsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_agent_sessions (
            session_id text PRIMARY KEY,
            agent_name text NOT NULL,
            state json NOT NULL,
            version integer NOT NULL DEFAULT 0 CHECK (version >= 0),
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createSessionsAgentUpdatedIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_agent_sessions_agent_updated " +
        "ON kern_agent_sessions (agent_name, updated_at DESC);";

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_agent_sessions') IS NOT NULL
            AND to_regclass('ix_kern_agent_sessions_agent_updated') IS NOT NULL;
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

        await ExecuteAsync(_createSessionsTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createSessionsAgentUpdatedIndexSql, connection, transaction, cancellationToken);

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
