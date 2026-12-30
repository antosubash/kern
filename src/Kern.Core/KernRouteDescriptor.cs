namespace Kern.Core;

public sealed record KernRouteDescriptor(
    IReadOnlyList<string> Methods,
    string Pattern,
    string? Name,
    string DisplayName);
