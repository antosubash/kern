namespace Kern.Core.Permissions;

/// <summary>
/// Fluent builder for configuring permissions granted to a startup-declared role.
/// </summary>
public sealed class KernRoleBuilder
{
    private readonly List<KernPermission> _grants = [];
    private readonly List<string> _errors = [];

    internal bool GrantsAllDeclared { get; private set; }

    internal IReadOnlyList<KernPermission> Grants => _grants;

    internal IReadOnlyList<string> Errors => _errors;

    /// <summary>
    /// Grants one or more strongly-typed permissions to this role.
    /// </summary>
    public KernRoleBuilder Grant(params ReadOnlySpan<KernPermission> permissions)
    {
        if (permissions.Length == 0)
        {
            _errors.Add("Role Grant(...) must specify at least one permission.");
            return this;
        }

        foreach (KernPermission permission in permissions)
        {
            if (permission.IsEmpty)
            {
                _errors.Add("Role Grant(...) received an empty KernPermission handle.");
                continue;
            }

            if (!_grants.Contains(permission))
            {
                _grants.Add(permission);
            }
        }

        return this;
    }

    /// <summary>
    /// Grants every permission declared in <see cref="KernPermissionsOptions"/> to this role.
    /// </summary>
    public KernRoleBuilder GrantAllDeclared()
    {
        GrantsAllDeclared = true;
        return this;
    }
}

/// <summary>
/// Configuration and compile-time declared permission/role registry for multi-node permissions.
/// </summary>
public sealed class KernPermissionsOptions
{
    private readonly Dictionary<KernPermission, KernPermissionDescriptor> _declaredPermissions = [];
    private readonly Dictionary<string, KernPermission> _permissionsByName = new(StringComparer.Ordinal);
    private readonly Dictionary<KernRole, DeclaredKernRole> _declaredRoles = [];
    private readonly Dictionary<string, KernRole> _rolesByName = new(StringComparer.Ordinal);
    private readonly List<string> _declarationErrors = [];

    /// <summary>
    /// Optional PostgreSQL connection string for <c>PostgresPermissionStore</c>.
    /// When omitted, <see cref="InMemoryPermissionStore"/> is used for local dev and tests.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Duration resolved per-user effective permission sets remain cached in <c>HybridCache</c>.
    /// </summary>
    public TimeSpan CacheTtl { get; set; } = KernPermissionsConstants.DefaultCacheTtl;

    /// <summary>
    /// When <see langword="true"/> (default), declared roles are upserted idempotently into the
    /// backing store on startup without modifying custom runtime roles.
    /// </summary>
    public bool SyncDeclaredRolesOnStartup { get; set; } = true;

    public IReadOnlyDictionary<KernPermission, KernPermissionDescriptor> DeclaredPermissions => _declaredPermissions;

    public IReadOnlyDictionary<KernRole, DeclaredKernRole> DeclaredRoles => _declaredRoles;

    internal IReadOnlyList<string> DeclarationErrors => _declarationErrors;

    /// <summary>
    /// Registers a single strongly-typed permission descriptor.
    /// </summary>
    public KernPermissionsOptions Register(KernPermissionDescriptor descriptor)
    {
        if (descriptor is null)
        {
            _declarationErrors.Add("Declared permission descriptor must not be null.");
            return this;
        }

        if (descriptor.Permission.IsEmpty)
        {
            _declarationErrors.Add("Declared permission handle must not be empty.");
            return this;
        }

        if (!KernPermissionValidation.TryValidatePermissionName(descriptor.Permission.Name, out string? nameError))
        {
            _declarationErrors.Add($"Declared permission '{descriptor.Permission.Name}' is invalid: {nameError}");
            return this;
        }

        if (_declaredPermissions.ContainsKey(descriptor.Permission))
        {
            _declarationErrors.Add($"Permission '{descriptor.Permission.Name}' is declared more than once.");
            return this;
        }

        if (!KernPermissionValidation.TryValidateDescription(descriptor.Description, out string? descError))
        {
            _declarationErrors.Add($"Permission '{descriptor.Permission.Name}' description is invalid: {descError}");
        }

        _declaredPermissions[descriptor.Permission] = descriptor;
        _permissionsByName[descriptor.Permission.Name] = descriptor.Permission;
        return this;
    }

    /// <summary>
    /// Registers a collection of strongly-typed permission descriptors (for example, <c>AppPermissions.All</c>).
    /// </summary>
    public KernPermissionsOptions Register(IEnumerable<KernPermissionDescriptor> descriptors)
    {
        if (descriptors is null)
        {
            _declarationErrors.Add("Declared permission descriptor collection must not be null.");
            return this;
        }

        foreach (KernPermissionDescriptor descriptor in descriptors)
        {
            Register(descriptor);
        }

        return this;
    }

    /// <summary>
    /// Declares a strongly-typed system/seed role and its initial permissions.
    /// </summary>
    public KernPermissionsOptions DeclareRole(
        KernRole role,
        Action<KernRoleBuilder>? configure = null,
        string? description = null)
    {
        if (role.IsEmpty)
        {
            _declarationErrors.Add("Declared role handle must not be empty.");
            return this;
        }

        if (!KernPermissionValidation.TryValidateRoleName(role.Name, out string? nameError))
        {
            _declarationErrors.Add($"Declared role '{role.Name}' is invalid: {nameError}");
            return this;
        }

        if (_declaredRoles.ContainsKey(role))
        {
            _declarationErrors.Add($"Role '{role.Name}' is declared more than once.");
            return this;
        }

        if (!KernPermissionValidation.TryValidateDescription(description, out string? descError))
        {
            _declarationErrors.Add($"Role '{role.Name}' description is invalid: {descError}");
        }

        KernRoleBuilder builder = new();
        configure?.Invoke(builder);

        foreach (string error in builder.Errors)
        {
            _declarationErrors.Add($"Role '{role.Name}': {error}");
        }

        _declaredRoles[role] = new DeclaredKernRole(
            role,
            description,
            builder.GrantsAllDeclared,
            [.. builder.Grants]);
        _rolesByName[role.Name] = role;
        return this;
    }

    public bool IsDeclared(KernPermission permission) =>
        !permission.IsEmpty && _declaredPermissions.ContainsKey(permission);

    public bool IsDeclaredRole(KernRole role) =>
        !role.IsEmpty && _declaredRoles.ContainsKey(role);

    /// <summary>
    /// Parses a wire/CLI/database permission string strictly against declared permissions (Rule 11).
    /// </summary>
    public bool TryParseDeclaredPermission(string? rawName, out KernPermission permission)
    {
        if (!string.IsNullOrEmpty(rawName) && _permissionsByName.TryGetValue(rawName, out permission))
        {
            return true;
        }

        permission = default;
        return false;
    }

    /// <summary>
    /// Parses a wire/CLI/database role string strictly against declared roles.
    /// </summary>
    public bool TryParseDeclaredRole(string? rawName, out KernRole role)
    {
        if (!string.IsNullOrEmpty(rawName) && _rolesByName.TryGetValue(rawName, out role))
        {
            return true;
        }

        role = default;
        return false;
    }

    /// <summary>
    /// Resolves the concrete declared permissions for a <see cref="DeclaredKernRole"/>.
    /// </summary>
    public IReadOnlyList<KernPermission> ResolveRolePermissions(DeclaredKernRole declaredRole)
    {
        ArgumentNullException.ThrowIfNull(declaredRole);

        if (declaredRole.GrantAllDeclared)
        {
            return [.. _declaredPermissions.Keys.Order()];
        }

        return [.. declaredRole.GrantedPermissions.Order()];
    }

    /// <summary>
    /// Validates all options, declared permissions, and declared role grants together (Rule 10).
    /// </summary>
    public IReadOnlyList<string> CollectValidationErrors()
    {
        List<string> errors = [.. _declarationErrors];

        if (CacheTtl <= TimeSpan.Zero || CacheTtl > KernPermissionsConstants.MaxCacheTtl)
        {
            errors.Add(
                $"Permissions.CacheTtl must be greater than zero and at most {KernPermissionsConstants.MaxCacheTtl}.");
        }

        foreach ((KernRole role, DeclaredKernRole declaredRole) in _declaredRoles)
        {
            foreach (KernPermission granted in declaredRole.GrantedPermissions)
            {
                if (!IsDeclared(granted))
                {
                    errors.Add(
                        $"Declared role '{role.Name}' grants undeclared permission '{granted.Name}'.");
                }
            }
        }

        return errors;
    }
}
