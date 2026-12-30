namespace Kern.Inertia;

/// <summary>
/// Marks a DTO, record, or struct for compile-time TypeScript prop generation via <c>Kern.Generators</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class KernPropsAttribute : Attribute
{
}
