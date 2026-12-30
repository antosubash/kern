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
}
