namespace Kern.Core.Routing;

/// <summary>
/// Marks a <c>partial</c> class whose <see cref="KernRouteAttribute"/> declarations are processed
/// at compile time by <c>KernRoutesGenerator</c> to emit strongly-typed C# route builders and
/// strict TypeScript route helpers.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KernRoutesAttribute : Attribute
{
}

/// <summary>
/// Declares a named HTTP route on a <see cref="KernRoutesAttribute"/> partial class.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class KernRouteAttribute : Attribute
{
    public KernRouteAttribute(string name, string pattern, string method = "GET")
    {
        Name = name;
        Pattern = pattern;
        Method = method;
    }

    public string Name { get; }

    public string Pattern { get; }

    public string Method { get; }
}

/// <summary>
/// Immutable compile-time route declaration emitted into <c>All</c> by <c>KernRoutesGenerator</c>
/// for explicit startup verification against ASP.NET Core's <c>EndpointDataSource</c> (Rules 10 &amp; 11).
/// </summary>
public sealed record KernDeclaredRoute(string Name, string Method, string Pattern);
