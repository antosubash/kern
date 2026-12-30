using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Verify.Verifiers;

public sealed class RoutesFrameworkVerifier : IKernVerifier
{
    public string Feature => "framework";

    public string Name => "framework:routes";

    public string Description => "Inspects registered HTTP routes for collisions and authorization metadata summary";

    public VerifyCategory Category => VerifyCategory.Framework;

    public Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        IEnumerable<EndpointDataSource> dataSources = context.App is IEndpointRouteBuilder routeBuilder
            ? routeBuilder.DataSources
            : context.Services.GetServices<EndpointDataSource>();

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<string> duplicates = [];

        int protectedCount = 0;
        int allowAnonymousCount = 0;
        int totalRouteEndpoints = 0;

        foreach (EndpointDataSource source in dataSources)
        {
            foreach (Endpoint endpoint in source.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                {
                    continue;
                }

                if (IsStaticAssetEndpoint(routeEndpoint))
                {
                    continue;
                }

                totalRouteEndpoints++;
                string rawPattern = routeEndpoint.RoutePattern.RawText ?? string.Empty;
                string pattern = rawPattern.Length == 0 ? "/" : rawPattern;
                if (!pattern.StartsWith('/', StringComparison.Ordinal))
                {
                    pattern = "/" + pattern;
                }

                HttpMethodMetadata? methodMetadata = routeEndpoint.Metadata.GetMetadata<HttpMethodMetadata>();
                IEnumerable<string> methods = methodMetadata is { HttpMethods.Count: > 0 }
                    ? methodMetadata.HttpMethods.Select(static m => m.ToUpperInvariant()).Distinct(StringComparer.Ordinal)
                    : ["ANY"];

                foreach (string method in methods)
                {
                    string key = $"{method} {pattern}";
                    if (!seen.Add(key))
                    {
                        duplicates.Add(key);
                    }
                }

                bool hasAllowAnonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
                bool hasAuthorize = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Count > 0;

                if (hasAllowAnonymous)
                {
                    allowAnonymousCount++;
                }
                else if (hasAuthorize)
                {
                    protectedCount++;
                }
            }
        }

        context.Evidence
            .Add("routeCount", totalRouteEndpoints)
            .Add("protectedRoutes", protectedCount)
            .Add("allowAnonymousRoutes", allowAnonymousCount);

        if (duplicates.Count > 0)
        {
            context.Evidence.Add("duplicateRoutes", string.Join(", ", duplicates));
            return Task.FromResult(VerifyOutcome.Fail(
                $"Detected {duplicates.Count} duplicate route registration(s): {string.Join(", ", duplicates)}."));
        }

        return Task.FromResult(VerifyOutcome.Pass(
            $"Verified {totalRouteEndpoints} registered route(s) with no method/pattern collisions."));
    }

    internal static bool IsStaticAssetEndpoint(RouteEndpoint endpoint)
    {
        string rawPattern = endpoint.RoutePattern.RawText ?? string.Empty;
        if (rawPattern.EndsWith(":file}", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return endpoint.Metadata.Any(static m =>
            m.GetType().Name.Contains("StaticAsset", StringComparison.Ordinal)
            || m.GetType().Namespace?.Contains("StaticAssets", StringComparison.Ordinal) == true);
    }
}
