namespace Kern.Data.Permissions;

internal static class PostgresPermissionSql
{
    public const string UpsertRoleDbClock = """
        INSERT INTO kern_roles (name, description, is_system, updated_at)
        VALUES (@name, @description, @isSystem, now())
        ON CONFLICT (name) DO UPDATE
        SET description = EXCLUDED.description,
            is_system = EXCLUDED.is_system,
            updated_at = now()
        RETURNING updated_at;
        """;

    public const string UpsertRoleClientClock = """
        INSERT INTO kern_roles (name, description, is_system, updated_at)
        VALUES (@name, @description, @isSystem, @updatedAt)
        ON CONFLICT (name) DO UPDATE
        SET description = EXCLUDED.description,
            is_system = EXCLUDED.is_system,
            updated_at = EXCLUDED.updated_at
        RETURNING updated_at;
        """;

    public const string DeleteRolePermissions = """
        DELETE FROM kern_role_permissions
        WHERE role_name = @roleName;
        """;

    public const string InsertRolePermission = """
        INSERT INTO kern_role_permissions (role_name, permission)
        VALUES (@roleName, @permission)
        ON CONFLICT (role_name, permission) DO NOTHING;
        """;

    public const string SelectRoleForDelete = """
        SELECT is_system
        FROM kern_roles
        WHERE name = @name
        FOR UPDATE;
        """;

    public const string DeleteRole = """
        DELETE FROM kern_roles
        WHERE name = @name;
        """;

    public const string GetRole = """
        SELECT name, description, is_system, updated_at
        FROM kern_roles
        WHERE name = @name;
        """;

    public const string ListRoles = """
        SELECT name, description, is_system, updated_at
        FROM kern_roles
        ORDER BY name ASC;
        """;

    public const string ListRolePermissions = """
        SELECT role_name, permission
        FROM kern_role_permissions
        ORDER BY role_name ASC, permission ASC;
        """;

    public const string GetRolePermissions = """
        SELECT permission
        FROM kern_role_permissions
        WHERE role_name = @roleName
        ORDER BY permission ASC;
        """;

    public const string RoleExists = """
        SELECT 1
        FROM kern_roles
        WHERE name = @name;
        """;

    public const string TouchRoleDbClock = """
        UPDATE kern_roles
        SET updated_at = now()
        WHERE name = @name;
        """;

    public const string TouchRoleClientClock = """
        UPDATE kern_roles
        SET updated_at = @updatedAt
        WHERE name = @name;
        """;

    public const string RevokeRolePermission = """
        DELETE FROM kern_role_permissions
        WHERE role_name = @roleName AND permission = @permission;
        """;

    public const string AssignUserRole = """
        INSERT INTO kern_user_roles (user_id, role_name)
        SELECT @userId, r.name
        FROM kern_roles r
        WHERE r.name = @roleName
        ON CONFLICT (user_id, role_name) DO NOTHING;
        """;

    public const string RemoveUserRole = """
        DELETE FROM kern_user_roles
        WHERE user_id = @userId AND role_name = @roleName;
        """;

    public const string GetUserRoles = """
        SELECT role_name
        FROM kern_user_roles
        WHERE user_id = @userId
        ORDER BY role_name ASC;
        """;

    public const string UpsertUserPermissionDbClock = """
        INSERT INTO kern_user_permissions (user_id, permission, effect, updated_at)
        VALUES (@userId, @permission, @effect, now())
        ON CONFLICT (user_id, permission) DO UPDATE
        SET effect = EXCLUDED.effect,
            updated_at = now();
        """;

    public const string UpsertUserPermissionClientClock = """
        INSERT INTO kern_user_permissions (user_id, permission, effect, updated_at)
        VALUES (@userId, @permission, @effect, @updatedAt)
        ON CONFLICT (user_id, permission) DO UPDATE
        SET effect = EXCLUDED.effect,
            updated_at = EXCLUDED.updated_at;
        """;

    public const string RemoveUserPermission = """
        DELETE FROM kern_user_permissions
        WHERE user_id = @userId AND permission = @permission;
        """;

    public const string GetUserDirectPermissions = """
        SELECT permission, effect, updated_at
        FROM kern_user_permissions
        WHERE user_id = @userId
        ORDER BY permission ASC;
        """;

    public const string GetUserEffectivePermissions = """
        SELECT permission
        FROM (
            SELECT rp.permission
            FROM kern_user_roles ur
            JOIN kern_role_permissions rp ON rp.role_name = ur.role_name
            WHERE ur.user_id = @userId
            UNION
            SELECT up.permission
            FROM kern_user_permissions up
            WHERE up.user_id = @userId AND up.effect = 'allow'
        ) AS allowed
        WHERE permission NOT IN (
            SELECT up.permission
            FROM kern_user_permissions up
            WHERE up.user_id = @userId AND up.effect = 'deny'
        )
        ORDER BY permission ASC;
        """;
}
