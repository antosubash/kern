using Kern.Core.Permissions;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Permissions;

#pragma warning disable CA2100 // All SQL statements are compile-time const literals in PostgresPermissionSql; all values are strictly parameterized.
/// <summary>
/// Multi-node <see cref="IPermissionStore"/> backed by PostgreSQL (<c>kern_roles</c>,
/// <c>kern_role_permissions</c>, <c>kern_user_roles</c>, <c>kern_user_permissions</c>),
/// using the authoritative database <c>now()</c> clock in production (or <see cref="TimeProvider"/>
/// when <c>useClientClock</c> is enabled for tests).
/// </summary>
public sealed class PostgresPermissionStore : IPermissionStore, IAsyncDisposable, IDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private bool _schemaEnsured;

    public PostgresPermissionStore(
        string connectionString,
        TimeProvider? timeProvider = null,
        bool useClientClock = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _useClientClock = useClientClock;
    }

    public string DriverName => "postgres";

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _schemaEnsured))
        {
            return;
        }

        await _schemaGate.WaitAsync(cancellationToken);
        try
        {
            if (_schemaEnsured)
            {
                return;
            }

            await PostgresPermissionsSchema.EnsureAsync(_dataSource, cancellationToken);
            Volatile.Write(ref _schemaEnsured, true);
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    public async Task<KernRoleDefinition> UpsertRoleAsync(
        KernRole role,
        string? description,
        bool isSystem,
        IReadOnlyCollection<KernPermission> permissions,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));
        ArgumentNullException.ThrowIfNull(permissions);

        if (!KernPermissionValidation.TryValidateDescription(description, out string? descError))
        {
            throw new ArgumentException(descError, nameof(description));
        }

        HashSet<KernPermission> normalized = [];
        foreach (KernPermission permission in permissions)
        {
            KernPermissionValidation.ValidatePermission(permission, nameof(permissions));
            normalized.Add(permission);
        }

        KernPermission[] ordered = [.. normalized.Order()];

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        DateTimeOffset updatedAt;
        await using (NpgsqlCommand upsertCmd = new(
            _useClientClock ? PostgresPermissionSql.UpsertRoleClientClock : PostgresPermissionSql.UpsertRoleDbClock,
            connection,
            transaction))
        {
            upsertCmd.Parameters.AddWithValue("name", role.Name);
            upsertCmd.Parameters.AddWithValue("description", (object?)description ?? DBNull.Value);
            upsertCmd.Parameters.AddWithValue("isSystem", isSystem);
            if (_useClientClock)
            {
                upsertCmd.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow();
            }

            object? scalar = await upsertCmd.ExecuteScalarAsync(cancellationToken);
            updatedAt = scalar is DateTime dt
                ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc))
                : (DateTimeOffset)scalar!;
        }

        await using (NpgsqlCommand clearCmd = new(PostgresPermissionSql.DeleteRolePermissions, connection, transaction))
        {
            clearCmd.Parameters.AddWithValue("roleName", role.Name);
            await clearCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (KernPermission permission in ordered)
        {
            await using NpgsqlCommand insertPermCmd = new(PostgresPermissionSql.InsertRolePermission, connection, transaction);
            insertPermCmd.Parameters.AddWithValue("roleName", role.Name);
            insertPermCmd.Parameters.AddWithValue("permission", permission.Name);
            await insertPermCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new KernRoleDefinition(role, description, isSystem, ordered, updatedAt);
    }

    public async Task<bool> DeleteRoleAsync(KernRole role, CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        object? isSystemObj;
        await using (NpgsqlCommand selectCmd = new(PostgresPermissionSql.SelectRoleForDelete, connection, transaction))
        {
            selectCmd.Parameters.AddWithValue("name", role.Name);
            isSystemObj = await selectCmd.ExecuteScalarAsync(cancellationToken);
        }

        if (isSystemObj is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (isSystemObj is true)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new InvalidOperationException($"System role '{role.Name}' cannot be deleted.");
        }

        await using (NpgsqlCommand deleteCmd = new(PostgresPermissionSql.DeleteRole, connection, transaction))
        {
            deleteCmd.Parameters.AddWithValue("name", role.Name);
            await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<KernRoleDefinition?> GetRoleAsync(KernRole role, CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);

        string? description;
        bool isSystem;
        DateTimeOffset updatedAt;

        await using (NpgsqlCommand roleCmd = new(PostgresPermissionSql.GetRole, connection))
        {
            roleCmd.Parameters.AddWithValue("name", role.Name);
            await using NpgsqlDataReader reader = await roleCmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            description = await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1);
            isSystem = reader.GetBoolean(2);
            updatedAt = await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken);
        }

        List<KernPermission> perms = [];
        await using (NpgsqlCommand permCmd = new(PostgresPermissionSql.GetRolePermissions, connection))
        {
            permCmd.Parameters.AddWithValue("roleName", role.Name);
            await using NpgsqlDataReader reader = await permCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                perms.Add(new KernPermission(reader.GetString(0)));
            }
        }

        return new KernRoleDefinition(role, description, isSystem, perms, updatedAt);
    }

    public async Task<IReadOnlyList<KernRoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);

        List<(KernRole Role, string? Description, bool IsSystem, DateTimeOffset UpdatedAt)> headers = [];
        await using (NpgsqlCommand rolesCmd = new(PostgresPermissionSql.ListRoles, connection))
        await using (NpgsqlDataReader reader = await rolesCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                headers.Add((
                    new KernRole(reader.GetString(0)),
                    await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1),
                    reader.GetBoolean(2),
                    await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken)));
            }
        }

        Dictionary<string, List<KernPermission>> permsByRole = new(StringComparer.Ordinal);
        await using (NpgsqlCommand permsCmd = new(PostgresPermissionSql.ListRolePermissions, connection))
        await using (NpgsqlDataReader reader = await permsCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                string roleName = reader.GetString(0);
                if (!permsByRole.TryGetValue(roleName, out List<KernPermission>? list))
                {
                    list = [];
                    permsByRole[roleName] = list;
                }

                list.Add(new KernPermission(reader.GetString(1)));
            }
        }

        List<KernRoleDefinition> definitions = new(headers.Count);
        foreach ((KernRole role, string? description, bool isSystem, DateTimeOffset updatedAt) in headers)
        {
            IReadOnlyList<KernPermission> perms = permsByRole.TryGetValue(role.Name, out List<KernPermission>? list)
                ? list
                : [];
            definitions.Add(new KernRoleDefinition(role, description, isSystem, perms, updatedAt));
        }

        return definitions;
    }

    public async Task<bool> GrantRolePermissionAsync(
        KernRole role,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (NpgsqlCommand existsCmd = new(PostgresPermissionSql.RoleExists, connection, transaction))
        {
            existsCmd.Parameters.AddWithValue("name", role.Name);
            if (await existsCmd.ExecuteScalarAsync(cancellationToken) is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }
        }

        int inserted;
        await using (NpgsqlCommand insertCmd = new(PostgresPermissionSql.InsertRolePermission, connection, transaction))
        {
            insertCmd.Parameters.AddWithValue("roleName", role.Name);
            insertCmd.Parameters.AddWithValue("permission", permission.Name);
            inserted = await insertCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (inserted > 0)
        {
            await TouchRoleAsync(connection, transaction, role.Name, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RevokeRolePermissionAsync(
        KernRole role,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        int deleted;
        await using (NpgsqlCommand deleteCmd = new(PostgresPermissionSql.RevokeRolePermission, connection, transaction))
        {
            deleteCmd.Parameters.AddWithValue("roleName", role.Name);
            deleteCmd.Parameters.AddWithValue("permission", permission.Name);
            deleted = await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (deleted > 0)
        {
            await TouchRoleAsync(connection, transaction, role.Name, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return deleted > 0;
    }

    public async Task<bool> AssignUserRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidateRole(role, nameof(role));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);

        await using (NpgsqlCommand existsCmd = new(PostgresPermissionSql.RoleExists, connection))
        {
            existsCmd.Parameters.AddWithValue("name", role.Name);
            if (await existsCmd.ExecuteScalarAsync(cancellationToken) is null)
            {
                return false;
            }
        }

        await using NpgsqlCommand assignCmd = new(PostgresPermissionSql.AssignUserRole, connection);
        assignCmd.Parameters.AddWithValue("userId", userId);
        assignCmd.Parameters.AddWithValue("roleName", role.Name);
        await assignCmd.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RemoveUserRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidateRole(role, nameof(role));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(PostgresPermissionSql.RemoveUserRole, connection);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("roleName", role.Name);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<KernRole>> GetUserRolesAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(PostgresPermissionSql.GetUserRoles, connection);
        cmd.Parameters.AddWithValue("userId", userId);

        List<KernRole> roles = [];
        await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            roles.Add(new KernRole(reader.GetString(0)));
        }

        return roles;
    }

    public async Task SetUserPermissionAsync(
        string userId,
        KernPermission permission,
        PermissionEffect effect,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        if (!Enum.IsDefined(effect))
        {
            throw new ArgumentOutOfRangeException(nameof(effect), effect, "Unknown permission effect.");
        }

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(
            _useClientClock ? PostgresPermissionSql.UpsertUserPermissionClientClock : PostgresPermissionSql.UpsertUserPermissionDbClock,
            connection);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("permission", permission.Name);
        cmd.Parameters.AddWithValue("effect", effect == PermissionEffect.Deny ? "deny" : "allow");
        if (_useClientClock)
        {
            cmd.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow();
        }

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> RemoveUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(PostgresPermissionSql.RemoveUserPermission, connection);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("permission", permission.Name);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<UserPermissionGrant>> GetUserDirectPermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(PostgresPermissionSql.GetUserDirectPermissions, connection);
        cmd.Parameters.AddWithValue("userId", userId);

        List<UserPermissionGrant> grants = [];
        await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            PermissionEffect effect = string.Equals(reader.GetString(1), "deny", StringComparison.Ordinal)
                ? PermissionEffect.Deny
                : PermissionEffect.Allow;
            grants.Add(new UserPermissionGrant(
                userId,
                new KernPermission(reader.GetString(0)),
                effect,
                await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken)));
        }

        return grants;
    }

    public async Task<IReadOnlyList<KernPermission>> GetUserEffectivePermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));

        await EnsureSchemaAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand cmd = new(PostgresPermissionSql.GetUserEffectivePermissions, connection);
        cmd.Parameters.AddWithValue("userId", userId);

        List<KernPermission> effective = [];
        await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            effective.Add(new KernPermission(reader.GetString(0)));
        }

        return effective;
    }

    public async ValueTask DisposeAsync()
    {
        _schemaGate.Dispose();
        await _dataSource.DisposeAsync();
    }

    public void Dispose()
    {
        _schemaGate.Dispose();
        _dataSource.Dispose();
    }

    private async Task TouchRoleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string roleName,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand touchCmd = new(
            _useClientClock ? PostgresPermissionSql.TouchRoleClientClock : PostgresPermissionSql.TouchRoleDbClock,
            connection,
            transaction);
        touchCmd.Parameters.AddWithValue("name", roleName);
        if (_useClientClock)
        {
            touchCmd.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow();
        }

        await touchCmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
#pragma warning restore CA2100
