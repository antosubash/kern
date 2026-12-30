using Npgsql;

namespace Kern.Auth.Stores;

internal static class PostgresAuthSchema
{
    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182648);";

    private const string _createSessionsTableSql = """
        CREATE TABLE IF NOT EXISTS kern_auth_sessions (
            id uuid PRIMARY KEY,
            session_key_hash text NOT NULL UNIQUE,
            user_id text NOT NULL,
            ticket bytea NOT NULL,
            created_at timestamptz NOT NULL,
            last_seen_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            revoked_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createSessionsUserActiveIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_auth_sessions_user_active
        ON kern_auth_sessions (user_id, last_seen_at DESC)
        WHERE revoked_at IS NULL;
        """;

    private const string _createSessionsExpiresIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_auth_sessions_expires
        ON kern_auth_sessions (expires_at);
        """;

    private const string _createDataProtectionKeysTableSql = """
        CREATE TABLE IF NOT EXISTS kern_data_protection_keys (
            friendly_name text PRIMARY KEY,
            xml text NOT NULL,
            created_at timestamptz NOT NULL
        );
        """;

    private const string _createApiTokensTableSql = """
        CREATE TABLE IF NOT EXISTS kern_api_tokens (
            id uuid PRIMARY KEY,
            token_hash text NOT NULL UNIQUE,
            user_id text NOT NULL,
            name text NOT NULL,
            scopes text[] NOT NULL,
            created_at timestamptz NOT NULL,
            last_used_at timestamptz NULL,
            expires_at timestamptz NULL,
            revoked_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createApiTokensUserActiveIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_api_tokens_user_active
        ON kern_api_tokens (user_id, created_at DESC)
        WHERE revoked_at IS NULL;
        """;

    private const string _createApiTokensExpiresIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_api_tokens_expires
        ON kern_api_tokens (expires_at)
        WHERE expires_at IS NOT NULL;
        """;

    private const string _createAuthTokensTableSql = """
        CREATE TABLE IF NOT EXISTS kern_auth_tokens (
            id uuid PRIMARY KEY,
            token_hash text NOT NULL UNIQUE,
            user_id text NOT NULL,
            purpose text NOT NULL CHECK (purpose IN ('email_verify', 'password_reset')),
            created_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            consumed_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createAuthTokensUserPurposeActiveIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_auth_tokens_user_purpose_active
        ON kern_auth_tokens (user_id, purpose, created_at DESC)
        WHERE consumed_at IS NULL;
        """;

    private const string _createAuthTokensExpiresIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_auth_tokens_expires
        ON kern_auth_tokens (expires_at);
        """;

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_auth_sessions') IS NOT NULL
            AND to_regclass('ix_kern_auth_sessions_user_active') IS NOT NULL
            AND to_regclass('ix_kern_auth_sessions_expires') IS NOT NULL
            AND to_regclass('kern_data_protection_keys') IS NOT NULL
            AND to_regclass('kern_api_tokens') IS NOT NULL
            AND to_regclass('ix_kern_api_tokens_user_active') IS NOT NULL
            AND to_regclass('ix_kern_api_tokens_expires') IS NOT NULL
            AND to_regclass('kern_auth_tokens') IS NOT NULL
            AND to_regclass('ix_kern_auth_tokens_user_purpose_active') IS NOT NULL
            AND to_regclass('ix_kern_auth_tokens_expires') IS NOT NULL;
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
        await ExecuteAsync(_createSessionsUserActiveIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createSessionsExpiresIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createDataProtectionKeysTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createApiTokensTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createApiTokensUserActiveIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createApiTokensExpiresIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createAuthTokensTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createAuthTokensUserPurposeActiveIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createAuthTokensExpiresIndexSql, connection, transaction, cancellationToken);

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

        Execute(_createSessionsTableSql, connection, transaction);
        Execute(_createSessionsUserActiveIndexSql, connection, transaction);
        Execute(_createSessionsExpiresIndexSql, connection, transaction);
        Execute(_createDataProtectionKeysTableSql, connection, transaction);
        Execute(_createApiTokensTableSql, connection, transaction);
        Execute(_createApiTokensUserActiveIndexSql, connection, transaction);
        Execute(_createApiTokensExpiresIndexSql, connection, transaction);
        Execute(_createAuthTokensTableSql, connection, transaction);
        Execute(_createAuthTokensUserPurposeActiveIndexSql, connection, transaction);
        Execute(_createAuthTokensExpiresIndexSql, connection, transaction);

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
