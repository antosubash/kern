using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Core;

public static class KernRouteInspector
{
    public static IReadOnlyList<KernRouteDescriptor> GetRoutes(IEnumerable<EndpointDataSource> endpointDataSources)
    {
        ArgumentNullException.ThrowIfNull(endpointDataSources);

        List<KernRouteDescriptor> routes = [];

        foreach (EndpointDataSource source in endpointDataSources)
        {
            foreach (Endpoint endpoint in source.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                {
                    continue;
                }

                string rawPattern = routeEndpoint.RoutePattern.RawText ?? string.Empty;
                string pattern = rawPattern.Length == 0 ? "/" : rawPattern;

                HttpMethodMetadata? methodMetadata = routeEndpoint.Metadata.GetMetadata<HttpMethodMetadata>();
                string[] methods = methodMetadata is { HttpMethods.Count: > 0 }
                    ? [.. methodMetadata.HttpMethods
                        .Select(static method => method.ToUpperInvariant())
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)]
                    : ["ANY"];

                string? name = routeEndpoint.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName;
                string displayName = routeEndpoint.DisplayName ?? pattern;

                routes.Add(new KernRouteDescriptor(methods, pattern, name, displayName));
            }
        }

        return [.. routes
            .OrderBy(static route => route.Pattern, StringComparer.Ordinal)
            .ThenBy(static route => string.Join(",", route.Methods), StringComparer.Ordinal)];
    }
}
