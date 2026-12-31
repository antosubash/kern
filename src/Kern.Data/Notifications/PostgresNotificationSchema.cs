using Npgsql;

namespace Kern.Data.Notifications;

internal static class PostgresNotificationSchema
{
    // Allocated advisory lock ID for kern_notifications / kern_notification_preferences.
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182656);";

    private const string _createNotificationsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_notifications (
            id uuid PRIMARY KEY,
            recipient_id text NOT NULL,
            type text NOT NULL,
            title text NOT NULL,
            body text NOT NULL,
            href text NULL,
            data jsonb NOT NULL DEFAULT '{}'::jsonb,
            read_at timestamptz NULL,
            created_at timestamptz NOT NULL
        ) WITH (
            fillfactor = 90,
            autovacuum_vacuum_scale_factor = 0.02,
            autovacuum_analyze_scale_factor = 0.02
        );
        """;

    private const string _createRecipientCreatedIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_notifications_recipient_created " +
        "ON kern_notifications (recipient_id, created_at DESC, id DESC);";

    private const string _createRecipientUnreadIndexSql =
        "CREATE INDEX IF NOT EXISTS ix_kern_notifications_recipient_unread " +
        "ON kern_notifications (recipient_id, created_at DESC) " +
        "WHERE read_at IS NULL;";

    private const string _createPreferencesTableSql = """
        CREATE TABLE IF NOT EXISTS kern_notification_preferences (
            recipient_id text NOT NULL,
            channel text NOT NULL,
            enabled boolean NOT NULL,
            updated_at timestamptz NOT NULL,
            PRIMARY KEY (recipient_id, channel)
        );
        """;

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_notifications') IS NOT NULL
            AND to_regclass('ix_kern_notifications_recipient_created') IS NOT NULL
            AND to_regclass('ix_kern_notifications_recipient_unread') IS NOT NULL
            AND to_regclass('kern_notification_preferences') IS NOT NULL;
        """;

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);

        // Lock-free fast-path avoids DDL ShareLock deadlocks against live DML during rolling deploys.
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

        await ExecuteAsync(_createNotificationsTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createRecipientCreatedIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createRecipientUnreadIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createPreferencesTableSql, connection, transaction, cancellationToken);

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
