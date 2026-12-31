using Npgsql;

namespace Kern.Data.Audit;

internal static class PostgresAuditSchema
{
    internal const long AdvisoryLockId = 739182663;

    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182663);";

    private const string _createTableSql = """
        CREATE TABLE IF NOT EXISTS kern_audit_events (
            id bigserial PRIMARY KEY,
            occurred_at timestamptz NOT NULL DEFAULT now(),
            action text NOT NULL,
            actor_type text NOT NULL,
            actor_id_hash text NULL,
            resource_type text NULL,
            resource_id_hash text NULL,
            resource_key text NULL,
            outcome text NOT NULL,
            trace_id text NULL,
            metadata_json jsonb NOT NULL DEFAULT '{}'::jsonb
        );
        """;

    private const string _createOccurredAtIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_audit_events_occurred_at
        ON kern_audit_events (occurred_at DESC, id DESC) INCLUDE (outcome);
        """;

    private const string _createActionIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_audit_events_action_occurred_at
        ON kern_audit_events (action, occurred_at DESC, id DESC);
        """;

    private const string _createActorIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_audit_events_actor_occurred_at
        ON kern_audit_events (actor_id_hash, occurred_at DESC, id DESC)
        WHERE actor_id_hash IS NOT NULL;
        """;

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_audit_events') IS NOT NULL
            AND to_regclass('ix_kern_audit_events_occurred_at') IS NOT NULL
            AND to_regclass('ix_kern_audit_events_action_occurred_at') IS NOT NULL
            AND to_regclass('ix_kern_audit_events_actor_occurred_at') IS NOT NULL;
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
        await ExecuteAsync(_createOccurredAtIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createActionIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createActorIndexSql, connection, transaction, cancellationToken);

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
