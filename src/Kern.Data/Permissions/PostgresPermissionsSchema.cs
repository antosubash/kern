using Npgsql;

namespace Kern.Data.Permissions;

internal static class PostgresPermissionsSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182662);";

    private const string _createRolesSql = """
        CREATE TABLE IF NOT EXISTS kern_roles (
            name text PRIMARY KEY,
            description text NULL,
            is_system boolean NOT NULL DEFAULT false,
            updated_at timestamptz NOT NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createRolePermissionsSql = """
        CREATE TABLE IF NOT EXISTS kern_role_permissions (
            role_name text NOT NULL REFERENCES kern_roles(name) ON DELETE CASCADE,
            permission text NOT NULL,
            PRIMARY KEY (role_name, permission)
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createUserRolesSql = """
        CREATE TABLE IF NOT EXISTS kern_user_roles (
            user_id text NOT NULL,
            role_name text NOT NULL REFERENCES kern_roles(name) ON DELETE CASCADE,
            PRIMARY KEY (user_id, role_name)
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        CREATE INDEX IF NOT EXISTS ix_kern_user_roles_role ON kern_user_roles (role_name);
        """;

    private const string _createUserPermissionsSql = """
        CREATE TABLE IF NOT EXISTS kern_user_permissions (
            user_id text NOT NULL,
            permission text NOT NULL,
            effect text NOT NULL CHECK (effect IN ('allow', 'deny')),
            updated_at timestamptz NOT NULL,
            PRIMARY KEY (user_id, permission)
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _schemaExistsSql = """
        SELECT to_regclass('kern_roles') IS NOT NULL
           AND to_regclass('kern_role_permissions') IS NOT NULL
           AND to_regclass('kern_user_roles') IS NOT NULL
           AND to_regclass('kern_user_permissions') IS NOT NULL;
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

        await ExecuteAsync(_createRolesSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createRolePermissionsSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createUserRolesSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createUserPermissionsSql, connection, transaction, cancellationToken);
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
