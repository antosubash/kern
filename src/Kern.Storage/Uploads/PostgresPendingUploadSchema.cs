using Npgsql;

namespace Kern.Storage.Uploads;

internal static class PostgresPendingUploadSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182657);";

    private const string _createTableSql = """
        CREATE TABLE IF NOT EXISTS kern_pending_uploads (
            upload_id uuid PRIMARY KEY,
            object_key text NOT NULL,
            safe_file_name text NOT NULL,
            declared_content_type text NOT NULL,
            declared_size bigint NOT NULL,
            owner_id text NULL,
            status smallint NOT NULL,
            custom_metadata_json jsonb NULL,
            created_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            confirmed_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createPendingExpiresIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_pending_uploads_pending_expires
        ON kern_pending_uploads (expires_at)
        WHERE status = 0;
        """;

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_pending_uploads') IS NOT NULL
            AND to_regclass('ix_kern_pending_uploads_pending_expires') IS NOT NULL;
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
        await ExecuteAsync(_createPendingExpiresIndexSql, connection, transaction, cancellationToken);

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
