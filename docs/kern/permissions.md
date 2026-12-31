# Multi-Node Roles & Permissions

Kern provides strongly-typed, multi-node roles and granular permissions built directly on ASP.NET Core's native `IAuthorizationPolicyProvider` and `AuthorizationHandler<TRequirement>`, backed by `HybridCache` and PostgreSQL (`PostgresPermissionStore`), with zero hardcoded strings in C# or TypeScript.

## Declare permissions and roles without hardcoded strings

Annotate enums with `[KernPermissions]` and `[KernRoles]`. `Kern.Generators` emits strongly-typed `KernPermission` and `KernRole` constants, an `All` registration collection, enum conversion extensions, and a strict TypeScript union type (`KernGeneratedTypeScriptPermissions.Content`):

```csharp
using System.ComponentModel;
using Kern.Core.Permissions;

namespace MyApp.Authorization;

[KernPermissions]
public enum AppPermission
{
    [Description("View tasks")]
    TasksRead,

    [Description("Create and edit tasks")]
    TasksWrite,

    [Description("Manage roles and user permissions")]
    PermissionsManage,
}

[KernRoles]
public enum AppRole
{
    Admin,
    Member,
}
```

Use `[KernKey("custom.key")]` only when renaming an enum member without migrating persisted database rows. Invalid or colliding keys fail the build with diagnostic `KERN003`.

## Register in `Bootstrap/AppOptions.cs`

```csharp
options.Packages.Add(new KernPermissionsPackage(permissions =>
{
    permissions.PostgresConnectionString = databaseConnectionString;
    permissions.Register(AppPermissions.All);
    permissions.DeclareRole(AppRoles.Admin, static role => role.GrantAllDeclared());
    permissions.DeclareRole(AppRoles.Member, static role => role.Grant(
        AppPermissions.TasksRead,
        AppPermissions.TasksWrite));
}));

options.Register = static registrar => registrar.SharePermissions();
```

## Protect routes and check permissions

Every runtime API accepts strongly-typed `KernPermission` and `KernRole` handles — never raw strings:

```csharp
api.MapGet("/admin/permissions", PermissionsHandler.List)
   .RequirePermission(AppPermissions.PermissionsManage);

api.MapPost("/tasks", TasksHandler.Create)
   .RequireAnyPermission(AppPermissions.TasksWrite, AppPermissions.PermissionsManage);

bool canWrite = await permissions.HasAsync(user, AppPermissions.TasksWrite, cancellationToken);
```

- **Effective resolution:** `(union of assigned role permissions) ∪ (direct user allow) \ (direct user deny)`. Explicit `deny` always wins.
- **API token safety:** Personal access tokens (`Authorization: Bearer`) are intersected with their granted `kern:scope` claims so bearer tokens cannot escalate.
- **Startup validation:** `KernPermissionsStartupValidator` fails startup loudly if any endpoint references an undeclared permission (Rules 10 & 11).

## CLI commands

| Command | Purpose |
| --- | --- |
| `permissions:list` | List all compile-time declared permissions |
| `permissions:roles` | List persisted roles and their granted permissions |
| `permissions:grant (--role <role> \| --user <userId>) <permission>` | Grant a declared permission to a role or user |
| `permissions:revoke (--role <role> \| --user <userId> [--deny]) <permission>` | Revoke a permission from a role, clear a user override, or record an explicit `--deny` |
