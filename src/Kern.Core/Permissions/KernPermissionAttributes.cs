namespace Kern.Core.Permissions;

/// <summary>
/// Marks an enum whose members represent compile-time declared application permissions.
/// <c>Kern.Generators</c> emits strongly-typed <see cref="KernPermission"/> constants, an <c>All</c>
/// registration array, extension helpers, and a strict TypeScript union type.
/// </summary>
[AttributeUsage(AttributeTargets.Enum, Inherited = false, AllowMultiple = false)]
public sealed class KernPermissionsAttribute : Attribute
{
    /// <summary>
    /// Optional generated static class name. Defaults to the enum name pluralized with <c>s</c>
    /// when it does not already end in <c>s</c> (for example, <c>AppPermission</c> -&gt; <c>AppPermissions</c>).
    /// </summary>
    public string? GeneratedClassName { get; set; }
}

/// <summary>
/// Marks an enum whose members represent compile-time declared application roles.
/// <c>Kern.Generators</c> emits strongly-typed <see cref="KernRole"/> constants, an <c>All</c>
/// array, and extension helpers.
/// </summary>
[AttributeUsage(AttributeTargets.Enum, Inherited = false, AllowMultiple = false)]
public sealed class KernRolesAttribute : Attribute
{
    /// <summary>
    /// Optional generated static class name. Defaults to the enum name pluralized with <c>s</c>
    /// when it does not already end in <c>s</c> (for example, <c>AppRole</c> -&gt; <c>AppRoles</c>).
    /// </summary>
    public string? GeneratedClassName { get; set; }
}

/// <summary>
/// Overrides the canonical storage and wire key generated for a <c>[KernPermissions]</c>,
/// <c>[KernRoles]</c>, or <c>[KernSettings]</c> member so C# symbols can be renamed without
/// migrating persisted database rows.
/// </summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
public sealed class KernKeyAttribute : Attribute
{
    public KernKeyAttribute(string key)
    {
        Key = key;
    }

    public string Key { get; }
}
