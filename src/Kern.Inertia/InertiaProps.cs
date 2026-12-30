namespace Kern.Inertia;

public sealed class InertiaProps : Dictionary<string, object?>
{
    public InertiaProps()
        : base(StringComparer.Ordinal)
    {
    }

    public InertiaProps(int capacity)
        : base(capacity, StringComparer.Ordinal)
    {
    }

    public InertiaProps(IDictionary<string, object?> dictionary)
        : base(dictionary, StringComparer.Ordinal)
    {
    }
}
