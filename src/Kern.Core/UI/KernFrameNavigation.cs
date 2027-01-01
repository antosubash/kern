namespace Kern.Core.UI;

/// <summary>
/// A single navigation link inside a Kern module frame (bottom bar, tablet rail, or desktop sidebar).
/// </summary>
public sealed record KernFrameNavLink(
    string Key,
    string Label,
    string Href,
    string Icon);

/// <summary>
/// A titled group of navigation links inside a Kern module frame.
/// </summary>
public sealed record KernFrameNavGroup(
    string? Label,
    IReadOnlyList<KernFrameNavLink> Links);

/// <summary>
/// Shared 24×24 stroke-only SVG icon paths used by Kern module frames (matching Karu's _frame icons).
/// </summary>
public static class KernFrameIcons
{
    private static readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal)
    {
        ["alert"] = "M12 4 2.8 20h18.4zM12 10v4.5M12 17.2v.1",
        ["back"] = "M15 5l-7 7 7 7",
        ["box"] = "M4 8l8-4 8 4v8l-8 4-8-4zM4 8l8 4 8-4M12 12v8",
        ["bug"] = "M8 9a4 4 0 0 1 8 0v5a4 4 0 0 1-8 0zM9 5.5 7.5 4M15 5.5 16.5 4M8 11H4M8 15l-3.5 2M16 11h4M16 15l3.5 2",
        ["check"] = "M5 12.5 10 17.5 19.5 7",
        ["clock"] = "M12 20.5a8.5 8.5 0 1 0 0-17 8.5 8.5 0 0 0 0 17zM12 7.5V12l3 2",
        ["close"] = "M6 6l12 12M18 6 6 18",
        ["cog"] = "M4 7h9M17 7h3M15 9.2a2.2 2.2 0 1 0 0-4.4 2.2 2.2 0 0 0 0 4.4zM4 17h3M11 17h9M9 19.2a2.2 2.2 0 1 0 0-4.4 2.2 2.2 0 0 0 0 4.4z",
        ["copy"] = "M9 9h11v11H9zM5 15H4V4h11v1",
        ["data"] = "M12 10.5c4.1 0 7-1.3 7-3s-2.9-3-7-3-7 1.3-7 3 2.9 3 7 3zM5 7.5v9c0 1.7 2.9 3 7 3s7-1.3 7-3v-9M5 12c0 1.7 2.9 3 7 3s7-1.3 7-3",
        ["eye"] = "M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12zM12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z",
        ["file"] = "M6 3.5h9l4 4V20.5H6zM14.5 3.5v4.5H19M9 12.5h7M9 16h5",
        ["flag"] = "M6 21V4h12l-2.5 4 2.5 4H6",
        ["flow"] = "M4 4h6v6H4zM14 14h6v6h-6zM10 7h7v7",
        ["grid"] = "M4 4h7v7H4zM13 4h7v4h-7zM13 11h7v9h-7zM4 14h7v6H4z",
        ["history"] = "M4 12a8 8 0 1 0 2.5-5.8L4 8.5M4 4v4.5h4.5M12 8v4.2l3 1.8",
        ["home"] = "M4 11 12 4l8 7v9h-5.5v-6h-5v6H4z",
        ["jobs"] = "M13 3 5 13.5h6L10.5 21 19 10h-6.2z",
        ["layers"] = "M12 3.5 3 8.5l9 5 9-5zM3.5 13l8.5 4.7L20.5 13M3.5 16.8l8.5 4.7 8.5-4.7",
        ["link"] = "M10 14a4 4 0 0 0 5.7 0l3-3A4 4 0 0 0 13 5.3l-1 1M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1",
        ["list"] = "M9 6.5h11M9 12h11M9 17.5h11M4.5 6.5v.1M4.5 12v.1M4.5 17.5v.1",
        ["log"] = "M5 5h14M5 10h14M5 15h9M5 20h6",
        ["mail"] = "M3.5 5.5h17v13h-17zM4 6.5l8 6.5 8-6.5",
        ["more"] = "M4 7h16M4 12h16M4 17h16",
        ["page"] = "M4 4.5h16v15H4zM4 9h16M9 9v10.5",
        ["person"] = "M12 11.5a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7zM5 20c.5-3.8 3.3-5.8 7-5.8s6.5 2 7 5.8",
        ["pulse"] = "M3 12h4l3-7 4 14 3-7h4",
        ["redo"] = "M20 9H9a5 5 0 0 0 0 10h4M16 5l4 4-4 4",
        ["search"] = "M10.5 17a6.5 6.5 0 1 0 0-13 6.5 6.5 0 0 0 0 13zM15.3 15.3 20 20",
        ["trash"] = "M4.5 7h15M9 7V4h6v3M6.5 7l1 13h9l1-13M10 11v5M14 11v5",
        ["users"] = "M9 11a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7zM2.5 20c.4-3.6 3-5.5 6.5-5.5s6.1 1.9 6.5 5.5M16 4.3a3.5 3.5 0 0 1 0 6.5M18.5 14.8c1.7.8 2.8 2.5 3 5.2",
    };

    public static string PathFor(string name) =>
        _paths.TryGetValue(name, out string? path) ? path : _paths["grid"];
}
