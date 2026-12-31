using Microsoft.CodeAnalysis;

namespace Kern.Generators;

/// <summary>
/// Diagnostic descriptors emitted by <see cref="KernPropsTypeScriptGenerator"/>.
/// </summary>
public static class DiagnosticDescriptors
{
    /// <summary>
    /// Diagnostic emitted when a property on a <c>[KernProps]</c> type cannot be mapped to a strict TypeScript type.
    /// </summary>
    public static readonly DiagnosticDescriptor UnsupportedPropType = new(
        id: "KERN001",
        title: "Unsupported KernProps property type",
        messageFormat: "Property '{0}' on '{1}' has unsupported type '{2}' and cannot be mapped to a strict TypeScript type",
        category: "Kern.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Only primitives, common string-serialized BCL types, enums, arrays/collections, string-keyed dictionaries, and nested [KernProps] types can be mapped to strict TypeScript types.");

    /// <summary>
    /// Diagnostic emitted when <c>[KernCan]</c> is misapplied or declares invalid/duplicate action keys.
    /// </summary>
    public static readonly DiagnosticDescriptor InvalidKernCanAttribute = new(
        id: "KERN002",
        title: "Invalid KernCan attribute",
        messageFormat: "Property '{0}' on '{1}' has an invalid [KernCan] declaration: {2}",
        category: "Kern.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[KernCan] requires a non-empty list of unique non-blank action keys on a string-keyed boolean dictionary property.");

    /// <summary>
    /// Diagnostic emitted when <c>[KernPermissions]</c> or <c>[KernRoles]</c> is misapplied or produces invalid/colliding keys.
    /// </summary>
    public static readonly DiagnosticDescriptor InvalidKernPermissionOrRoleDeclaration = new(
        id: "KERN003",
        title: "Invalid KernPermissions or KernRoles declaration",
        messageFormat: "Enum '{0}' has an invalid permission/role declaration: {1}",
        category: "Kern.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[KernPermissions] and [KernRoles] enums must define at least one member with unique, valid canonical keys and a valid generated class name.");

    /// <summary>
    /// Diagnostic emitted when <c>[KernSettings]</c> is misapplied or declares invalid public setting types.
    /// </summary>
    public static readonly DiagnosticDescriptor InvalidKernSettingsDeclaration = new(
        id: "KERN004",
        title: "Invalid KernSettings declaration",
        messageFormat: "Type '{0}' has an invalid [KernSettings] declaration: {1}",
        category: "Kern.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[KernSettings] classes must be partial, declare at least one strongly-typed setting key member, and use TypeScript-mappable types for public settings.");

    /// <summary>
    /// Diagnostic emitted when a <c>[KernRoutes]</c> or <c>[KernRoute]</c> declaration is invalid.
    /// </summary>
    public static readonly DiagnosticDescriptor InvalidKernRoute = new(
        id: "KERN005",
        title: "Invalid KernRoute declaration",
        messageFormat: "Invalid [KernRoute] declaration on '{0}': {1}",
        category: "Kern.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[KernRoutes] must be applied to a partial class with unique route names, valid HTTP methods, and valid route parameter templates.");
}
