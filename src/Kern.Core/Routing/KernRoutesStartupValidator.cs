using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Core.Routing;

/// <summary>
/// Verifies at startup that every declared <see cref="KernDeclaredRoute"/> registered via
/// <c>options.Routes.DeclareRoutes(...)</c> is actually mapped in ASP.NET Core's
/// <see cref="EndpointDataSource"/> with a matching HTTP method and route pattern (Rules 10 &amp; 11).
/// </summary>
public static class KernRoutesStartupValidator
{
    public static IReadOnlyList<string> CollectErrors(WebApplication app, KernRouteOptions routeOptions)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(routeOptions);

        if (routeOptions.DeclaredRoutes.Count == 0)
        {
            return [];
        }

        IReadOnlyList<KernRouteDescriptor> mappedRoutes = KernRouteInspector.GetRoutes(
            ((IEndpointRouteBuilder)app).DataSources);

        List<string> errors = [];
        HashSet<string> seenNames = new(StringComparer.Ordinal);

        foreach (KernDeclaredRoute declared in routeOptions.DeclaredRoutes)
        {
            if (declared is null)
            {
                errors.Add("Routes: DeclaredRoutes must not contain null entries.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(declared.Name))
            {
                errors.Add("Routes: Declared route name must not be blank.");
                continue;
            }

            if (!seenNames.Add(declared.Name))
            {
                errors.Add($"Routes: Duplicate declared route name '{declared.Name}'.");
                continue;
            }

            string normalizedPattern = NormalizePattern(declared.Pattern);
            bool matched = mappedRoutes.Any(route =>
                route.Methods.Any(m => string.Equals(m, declared.Method, StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(NormalizePattern(route.Pattern), normalizedPattern, StringComparison.Ordinal));

            if (!matched)
            {
                errors.Add(
                    $"Routes: Declared route '{declared.Name}' ({declared.Method} {declared.Pattern}) is not mapped in EndpointDataSource.");
            }
        }

        return errors;
    }

    internal static string NormalizePattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "/";
        }

        string trimmed = pattern.Trim();
        if (!trimmed.StartsWith('/', StringComparison.Ordinal))
        {
            trimmed = "/" + trimmed;
        }

        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }
}
