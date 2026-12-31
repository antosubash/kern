using Npgsql;

namespace Kern.Data.Webhooks;

internal static class PostgresWebhookSchema
{
    // Allocated advisory lock ID for kern_webhook_endpoints / kern_webhook_deliveries.
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182658);";

    private const string _createEndpointsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_webhook_endpoints (
            id uuid PRIMARY KEY,
            url text NOT NULL,
            secret_protected text NOT NULL,
            event_types text[] NOT NULL,
            enabled boolean NOT NULL DEFAULT true,
            consecutive_failures integer NOT NULL DEFAULT 0 CHECK (consecutive_failures >= 0),
            disabled_at timestamptz NULL,
            disabled_reason text NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL
        );
        """;

    private const string _createEndpointsIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_webhook_endpoints_enabled_created
        ON kern_webhook_endpoints (enabled, created_at DESC, id DESC);
        """;

    private const string _createDeliveriesTableSql = """
        CREATE TABLE IF NOT EXISTS kern_webhook_deliveries (
            id uuid PRIMARY KEY,
            endpoint_id uuid NOT NULL REFERENCES kern_webhook_endpoints(id) ON DELETE CASCADE,
            event_type text NOT NULL,
            status smallint NOT NULL,
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            max_attempts integer NOT NULL CHECK (max_attempts > 0),
            last_status_code integer NULL,
            last_latency_ms double precision NULL,
            last_error_type text NULL,
            next_attempt_at timestamptz NULL,
            delivered_at timestamptz NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL
        );
        """;

    private const string _createDeliveriesByEndpointIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_webhook_deliveries_endpoint_created
        ON kern_webhook_deliveries (endpoint_id, created_at DESC, id DESC);
        """;

    private const string _createDeliveriesCreatedIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_webhook_deliveries_created
        ON kern_webhook_deliveries (created_at DESC, id DESC);
        """;

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_webhook_endpoints') IS NOT NULL
            AND to_regclass('ix_kern_webhook_endpoints_enabled_created') IS NOT NULL
            AND to_regclass('kern_webhook_deliveries') IS NOT NULL
            AND to_regclass('ix_kern_webhook_deliveries_endpoint_created') IS NOT NULL
            AND to_regclass('ix_kern_webhook_deliveries_created') IS NOT NULL;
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

        await ExecuteAsync(_createEndpointsTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createEndpointsIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createDeliveriesTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createDeliveriesByEndpointIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createDeliveriesCreatedIndexSql, connection, transaction, cancellationToken);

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
