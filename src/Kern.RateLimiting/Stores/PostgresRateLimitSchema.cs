using Npgsql;

namespace Kern.RateLimiting.Stores;

internal static class PostgresRateLimitSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182650);";

    private const string _createTableSql = """
        CREATE TABLE IF NOT EXISTS kern_rate_limits (
            partition_key text NOT NULL,
            window_start timestamptz NOT NULL,
            window_end timestamptz NOT NULL,
            hit_count integer NOT NULL,
            PRIMARY KEY (partition_key, window_start)
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createWindowEndIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_rate_limits_window_end
        ON kern_rate_limits (window_end);
        """;

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_rate_limits') IS NOT NULL
            AND to_regclass('ix_kern_rate_limits_window_end') IS NOT NULL;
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
        await ExecuteAsync(_createWindowEndIndexSql, connection, transaction, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    public static void Ensure(NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        using NpgsqlConnection connection = dataSource.OpenConnection();

        // Avoid DDL ShareLock deadlocks with concurrent DML once schema objects already exist.
        if (SchemaExists(connection, transaction: null))
        {
            return;
        }

        using NpgsqlTransaction transaction = connection.BeginTransaction();

        // Guard DDL with a transaction-scoped advisory lock so concurrent nodes cannot race.
        Execute(_advisoryLockSql, connection, transaction);
        if (SchemaExists(connection, transaction))
        {
            transaction.Commit();
            return;
        }

        Execute(_createTableSql, connection, transaction);
        Execute(_createWindowEndIndexSql, connection, transaction);

        transaction.Commit();
    }

    private static async Task<bool> SchemaExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(_schemaExistsSql, connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static bool SchemaExists(NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        using NpgsqlCommand command = new(_schemaExistsSql, connection, transaction);
        return command.ExecuteScalar() is true;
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

    private static void Execute(
        string sql,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
#pragma warning disable CA2100 // Every caller passes a compile-time const DDL literal with zero user input.
        using NpgsqlCommand command = new(sql, connection, transaction);
#pragma warning restore CA2100
        command.ExecuteNonQuery();
    }
}
