using System.ComponentModel;
using Kern.Core.Permissions;

namespace Kern.Playground.Authorization;

/// <summary>
/// Compile-time declared Playground permissions. <c>Kern.Generators</c> emits the strongly-typed
/// <c>AppPermissions</c> registry and TypeScript <c>AppPermission</c> union type.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "AppPermission is a compile-time enum of application permissions, not a legacy CAS IPermission.")]
[KernPermissions]
public enum AppPermission
{
    [Description("View tasks")]
    TasksRead,

    [Description("Create and edit tasks")]
    TasksWrite,

    [Description("Delete tasks")]
    TasksDelete,

    [Description("View audit logs")]
    AuditRead,

    [Description("Manage global application settings")]
    SettingsManage,

    [Description("Manage roles and user permissions")]
    PermissionsManage,
}

/// <summary>
/// Compile-time declared Playground roles. <c>Kern.Generators</c> emits the strongly-typed
/// <c>AppRoles</c> registry.
/// </summary>
[KernRoles]
public enum AppRole
{
    Admin,
    Member,
}
