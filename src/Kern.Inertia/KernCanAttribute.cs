namespace Kern.Inertia;

/// <summary>
/// Declares the exact capability action keys emitted on a <c>[KernProps]</c> string-keyed boolean dictionary property
/// so <c>Kern.Generators</c> generates a strict closed TypeScript object type (zero <c>any</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class KernCanAttribute : Attribute
{
    public KernCanAttribute(params string[] actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        Actions = actions;
    }

    public IReadOnlyList<string> Actions { get; }
}
