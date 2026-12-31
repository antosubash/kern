using Npgsql;

namespace Kern.Auth.Stores;

/// <summary>
/// Additive PostgreSQL schema for TOTP secrets, recovery code hashes, passkeys, and single-use
/// WebAuthn challenges. Uses a dedicated advisory lock (<c>739182659</c>) so existing
/// <c>kern_auth_sessions</c> and lock <c>739182648</c> remain untouched during rolling deploys.
/// </summary>
internal static class PostgresMfaSchema
{
    internal const long AdvisoryLockId = 739182659;

    private const string _advisoryLockSql = "SELECT pg_advisory_xact_lock(739182659);";

    private const string _createTotpTableSql = """
        CREATE TABLE IF NOT EXISTS kern_auth_totp (
            user_id text PRIMARY KEY,
            protected_secret text NOT NULL,
            is_enabled boolean NOT NULL DEFAULT false,
            last_used_time_step bigint NULL,
            created_at timestamptz NOT NULL,
            confirmed_at timestamptz NULL,
            updated_at timestamptz NOT NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createRecoveryCodesTableSql = """
        CREATE TABLE IF NOT EXISTS kern_auth_recovery_codes (
            id uuid PRIMARY KEY,
            user_id text NOT NULL,
            code_hash text NOT NULL UNIQUE,
            created_at timestamptz NOT NULL,
            consumed_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createRecoveryCodesUserActiveIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_auth_recovery_codes_user_active
        ON kern_auth_recovery_codes (user_id)
        WHERE consumed_at IS NULL;
        """;

    private const string _createPasskeysTableSql = """
        CREATE TABLE IF NOT EXISTS kern_auth_passkeys (
            credential_id bytea PRIMARY KEY,
            user_id text NOT NULL,
            public_key bytea NOT NULL,
            name text NULL,
            sign_count bigint NOT NULL CHECK (sign_count >= 0),
            transports text[] NOT NULL,
            is_user_verified boolean NOT NULL,
            is_backup_eligible boolean NOT NULL,
            is_backed_up boolean NOT NULL,
            attestation_object bytea NOT NULL,
            client_data_json bytea NOT NULL,
            aaguid bytea NOT NULL,
            created_at timestamptz NOT NULL,
            last_used_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createPasskeysUserIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_auth_passkeys_user
        ON kern_auth_passkeys (user_id, created_at DESC);
        """;

    private const string _createPasskeyChallengesTableSql = """
        CREATE TABLE IF NOT EXISTS kern_auth_passkey_challenges (
            id uuid PRIMARY KEY,
            challenge_hash text NOT NULL UNIQUE,
            purpose text NOT NULL CHECK (purpose IN ('attestation', 'assertion')),
            user_id text NULL,
            state_json text NOT NULL,
            created_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            consumed_at timestamptz NULL
        ) WITH (
            fillfactor = 80,
            autovacuum_vacuum_scale_factor = 0.01,
            autovacuum_analyze_scale_factor = 0.01
        );
        """;

    private const string _createPasskeyChallengesExpiresIndexSql = """
        CREATE INDEX IF NOT EXISTS ix_kern_auth_passkey_challenges_expires
        ON kern_auth_passkey_challenges (expires_at);
        """;

    private const string _schemaExistsSql = """
        SELECT
            to_regclass('kern_auth_totp') IS NOT NULL
            AND to_regclass('kern_auth_recovery_codes') IS NOT NULL
            AND to_regclass('ix_kern_auth_recovery_codes_user_active') IS NOT NULL
            AND to_regclass('kern_auth_passkeys') IS NOT NULL
            AND to_regclass('ix_kern_auth_passkeys_user') IS NOT NULL
            AND to_regclass('kern_auth_passkey_challenges') IS NOT NULL
            AND to_regclass('ix_kern_auth_passkey_challenges_expires') IS NOT NULL;
        """;

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);

        // Lock-free fast-path avoids DDL ShareLock deadlocks against live DML once tables exist.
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

        await ExecuteAsync(_createTotpTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createRecoveryCodesTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createRecoveryCodesUserActiveIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createPasskeysTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createPasskeysUserIndexSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createPasskeyChallengesTableSql, connection, transaction, cancellationToken);
        await ExecuteAsync(_createPasskeyChallengesExpiresIndexSql, connection, transaction, cancellationToken);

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
