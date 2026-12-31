using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticAssets;

namespace Kern.Core;

public static class KernRouteInspector
{
    public static IReadOnlyList<KernRouteDescriptor> GetRoutes(IEnumerable<EndpointDataSource> endpointDataSources) =>
        GetRoutes(endpointDataSources, includeStaticAssets: false);

    public static IReadOnlyList<KernRouteDescriptor> GetRoutes(
        IEnumerable<EndpointDataSource> endpointDataSources,
        bool includeStaticAssets)
    {
        ArgumentNullException.ThrowIfNull(endpointDataSources);

        List<KernRouteDescriptor> routes = [];
        HashSet<(string Pattern, string MethodsKey, string? Name)> seen = [];

        foreach (EndpointDataSource source in EnumerateDataSources(endpointDataSources))
        {
            if (!includeStaticAssets && IsStaticAssetsDataSource(source))
            {
                continue;
            }

            foreach (Endpoint endpoint in source.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                {
                    continue;
                }

                if (!includeStaticAssets && IsStaticAssetEndpoint(routeEndpoint))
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

                string methodsKey = string.Join(",", methods);
                string? name = routeEndpoint.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName;
                if (!seen.Add((pattern, methodsKey, name)))
                {
                    continue;
                }

                string displayName = routeEndpoint.DisplayName ?? pattern;
                routes.Add(new KernRouteDescriptor(methods, pattern, name, displayName));
            }
        }

        return [.. routes
            .OrderBy(static route => route.Pattern, StringComparer.Ordinal)
            .ThenBy(static route => string.Join(",", route.Methods), StringComparer.Ordinal)];
    }

    internal static IEnumerable<EndpointDataSource> EnumerateDataSources(
        IEnumerable<EndpointDataSource> roots)
    {
        HashSet<EndpointDataSource> visited = [];
        Queue<EndpointDataSource> queue = new();

        foreach (EndpointDataSource root in roots)
        {
            if (root is not null && visited.Add(root))
            {
                queue.Enqueue(root);
            }
        }

        while (queue.Count > 0)
        {
            EndpointDataSource current = queue.Dequeue();
            if (current is CompositeEndpointDataSource composite)
            {
                foreach (EndpointDataSource child in composite.DataSources)
                {
                    if (child is not null && visited.Add(child))
                    {
                        queue.Enqueue(child);
                    }
                }

                continue;
            }

            yield return current;
        }
    }

    private static bool IsStaticAssetsDataSource(EndpointDataSource source) =>
        string.Equals(
            source.GetType().FullName,
            "Microsoft.AspNetCore.StaticAssets.StaticAssetsEndpointDataSource",
            StringComparison.Ordinal);

    private static bool IsStaticAssetEndpoint(RouteEndpoint endpoint)
    {
        if (endpoint.Metadata.GetMetadata<StaticAssetDescriptor>() is not null)
        {
            return true;
        }

        return string.Equals(endpoint.RoutePattern.RawText, "{**path:file}", StringComparison.Ordinal)
            && endpoint.Metadata.GetMetadata<EndpointNameMetadata>() is null;
    }
}
