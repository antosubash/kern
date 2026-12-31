using System.Text.RegularExpressions;
using Kern.Core.OpenApi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Kern.Verify.Verifiers;

/// <summary>
/// Verifies that every API route matching <see cref="KernOpenApiOptions.RoutePrefix"/> is present in
/// the generated OpenAPI document with at least one documented response, or explicitly opts out via
/// <see cref="KernOpenApiExcludeFromResponseVerificationMetadata"/>.
/// </summary>
public sealed partial class OpenApiResponseVerifier : IKernVerifier
{
    public string Feature => "framework";

    public string Name => "framework:openapi-responses";

    public string Description => "Verifies that every API route documents at least one response in the OpenAPI document";

    public VerifyCategory Category => VerifyCategory.Framework;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        KernOpenApiOptions? openApiOptions = context.Services.GetService<KernOpenApiOptions>();
        string documentName = openApiOptions?.DocumentName ?? KernOpenApiOptions.DefaultDocumentName;
        string routePrefix = openApiOptions?.ResolveNormalizedRoutePrefix() ?? KernOpenApiOptions.DefaultRoutePrefix;

        bool isRegistered = context.Services.GetServices<KernOpenApiRegisteredDocument>()
            .Any(d => string.Equals(d.Name, documentName, StringComparison.Ordinal));
        IOpenApiDocumentProvider? provider = isRegistered
            ? context.Services.GetKeyedService<IOpenApiDocumentProvider>(documentName)
            : null;
        if (provider is null)
        {
            return VerifyOutcome.Skip(
                $"OpenAPI document '{documentName}' is not registered in this application; skipping OpenAPI response coverage check.");
        }

        OpenApiDocument document = await provider.GetOpenApiDocumentAsync(cancellationToken);
        Dictionary<string, IOpenApiPathItem> pathsByNormalizedKey = new(StringComparer.OrdinalIgnoreCase);
        if (document.Paths is not null)
        {
            foreach ((string key, IOpenApiPathItem pathItem) in document.Paths)
            {
                pathsByNormalizedKey[NormalizeRouteTemplate(key)] = pathItem;
            }
        }

        IEnumerable<EndpointDataSource> dataSources = context.App is IEndpointRouteBuilder routeBuilder
            ? routeBuilder.DataSources
            : context.Services.GetServices<EndpointDataSource>();

        int checkedOperations = 0;
        int optedOutRoutes = 0;
        List<string> missing = [];

        foreach (EndpointDataSource source in dataSources)
        {
            foreach (Endpoint endpoint in source.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint
                    || RoutesFrameworkVerifier.IsStaticAssetEndpoint(routeEndpoint))
                {
                    continue;
                }

                string rawPattern = routeEndpoint.RoutePattern.RawText ?? string.Empty;
                string pattern = rawPattern.StartsWith('/', StringComparison.Ordinal) ? rawPattern : "/" + rawPattern;
                if (!MatchesPrefix(pattern, routePrefix))
                {
                    continue;
                }

                if (endpoint.Metadata.GetMetadata<KernOpenApiExcludeFromResponseVerificationMetadata>() is not null)
                {
                    optedOutRoutes++;
                    continue;
                }

                if (endpoint.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>() is { ExcludeFromDescription: true })
                {
                    optedOutRoutes++;
                    continue;
                }

                string normalizedPattern = NormalizeRouteTemplate(pattern);
                HttpMethodMetadata? methodMetadata = routeEndpoint.Metadata.GetMetadata<HttpMethodMetadata>();
                IEnumerable<string> methods = methodMetadata is { HttpMethods.Count: > 0 }
                    ? methodMetadata.HttpMethods.Select(static m => m.ToUpperInvariant()).Distinct(StringComparer.Ordinal)
                    : [];

                foreach (string method in methods)
                {
                    if (string.Equals(method, "HEAD", StringComparison.Ordinal)
                        || string.Equals(method, "OPTIONS", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    checkedOperations++;
                    if (!TryFindOperation(pathsByNormalizedKey, normalizedPattern, method, out OpenApiOperation? operation))
                    {
                        missing.Add($"{method} {pattern} (missing from OpenAPI document)");
                        continue;
                    }

                    if (operation?.Responses is not { Count: > 0 })
                    {
                        missing.Add($"{method} {pattern} (no documented responses)");
                    }
                }
            }
        }

        context.Evidence
            .Add("documentName", documentName)
            .Add("routePrefix", routePrefix)
            .Add("checkedOperations", checkedOperations)
            .Add("optedOutRoutes", optedOutRoutes)
            .Add("missingCount", missing.Count);

        if (missing.Count > 0)
        {
            missing.Sort(StringComparer.Ordinal);
            context.Evidence.Add("missingRoutes", string.Join(", ", missing));
            return VerifyOutcome.Fail(
                $"Found {missing.Count} API operation(s) without documented OpenAPI responses: {string.Join(", ", missing)}.");
        }

        return VerifyOutcome.Pass(
            $"Verified {checkedOperations} API operation(s) have documented responses in OpenAPI document '{documentName}' ({optedOutRoutes} opted out).");
    }

    private static bool TryFindOperation(
        Dictionary<string, IOpenApiPathItem> paths,
        string normalizedPattern,
        string httpMethod,
        out OpenApiOperation? operation)
    {
        operation = null;
        if (!paths.TryGetValue(normalizedPattern, out IOpenApiPathItem? pathItem)
            || pathItem.Operations is null)
        {
            return false;
        }

        HttpMethod targetMethod = new(httpMethod);
        return pathItem.Operations.TryGetValue(targetMethod, out operation);
    }

    private static bool MatchesPrefix(string path, string prefix)
    {
        if (string.Equals(prefix, "/", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(path, prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && path.Length > prefix.Length
            && path[prefix.Length] == '/';
    }

    private static string NormalizeRouteTemplate(string route)
    {
        string trimmed = route.Trim();
        if (!trimmed.StartsWith('/', StringComparison.Ordinal))
        {
            trimmed = "/" + trimmed;
        }

        if (trimmed.Length > 1 && trimmed.EndsWith('/', StringComparison.Ordinal))
        {
            trimmed = trimmed.TrimEnd('/');
        }

        return RouteParameterConstraintRegex().Replace(trimmed, "{$1}");
    }

    [GeneratedRegex(@"\{\*{0,2}([^}:?]+)(?::[^}?]+)?\??\}", RegexOptions.CultureInvariant)]
    private static partial Regex RouteParameterConstraintRegex();
}
