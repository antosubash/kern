using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Core.Features;

/// <summary>
/// Validates at startup that every feature flag referenced by endpoint <c>.RequireFeature(...)</c>
/// metadata is valid and explicitly declared in <see cref="KernFeatureFlagsOptions"/> (Rules 10 &amp; 11).
/// </summary>
public static class KernFeatureFlagsStartupValidator
{
    public static void Validate(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        IReadOnlyList<string> errors = CollectErrors(app);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static IReadOnlyList<string> CollectErrors(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        List<string> errors = [];
        List<FeatureReference> references = [];
        CollectEndpointFeatureReferences(((IEndpointRouteBuilder)app).DataSources, references, errors);

        KernFeatureFlagsOptions? options = app.Services.GetService<KernFeatureFlagsOptions>();
        if (references.Count == 0)
        {
            return errors;
        }

        if (options is null)
        {
            foreach (FeatureReference reference in references)
            {
                errors.Add(
                    $"Feature flag '{reference.FeatureName}' referenced by {reference.Source} cannot be resolved because feature flags are not registered.");
            }

            return errors;
        }

        foreach (FeatureReference reference in references)
        {
            if (!options.IsDeclared(reference.FeatureName))
            {
                errors.Add(
                    $"Feature flag '{reference.FeatureName}' referenced by {reference.Source} is not declared in KernFeatureFlagsOptions.");
            }
        }

        return errors;
    }

    private static void CollectEndpointFeatureReferences(
        IEnumerable<EndpointDataSource> roots,
        List<FeatureReference> references,
        List<string> errors)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach (EndpointDataSource source in KernRouteInspector.EnumerateDataSources(roots))
        {
            foreach (Endpoint endpoint in source.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                {
                    continue;
                }

                IReadOnlyList<FeatureRequirementMetadata> requirements =
                    routeEndpoint.Metadata.GetOrderedMetadata<FeatureRequirementMetadata>();
                if (requirements.Count == 0)
                {
                    continue;
                }

                string endpointLabel = FormatEndpointLabel(routeEndpoint);
                foreach (FeatureRequirementMetadata requirement in requirements)
                {
                    if (!KernFeatureFlagValidation.TryValidateName(requirement.FeatureName, out string? nameError))
                    {
                        string invalidKey = $"invalid:{endpointLabel}:{requirement.FeatureName}";
                        if (seen.Add(invalidKey))
                        {
                            errors.Add($"Endpoint {endpointLabel} has an invalid feature flag name: {nameError}");
                        }

                        continue;
                    }

                    string dedupKey = $"{endpointLabel}|{requirement.FeatureName}";
                    if (seen.Add(dedupKey))
                    {
                        references.Add(new FeatureReference(requirement.FeatureName, endpointLabel));
                    }
                }
            }
        }
    }

    private static string FormatEndpointLabel(RouteEndpoint endpoint)
    {
        string rawPattern = endpoint.RoutePattern.RawText ?? string.Empty;
        string pattern = rawPattern.Length == 0
            ? "/"
            : rawPattern.StartsWith('/', StringComparison.Ordinal) ? rawPattern : "/" + rawPattern;

        HttpMethodMetadata? methodMetadata = endpoint.Metadata.GetMetadata<HttpMethodMetadata>();
        string methods = methodMetadata is { HttpMethods.Count: > 0 }
            ? string.Join(",", methodMetadata.HttpMethods.Select(static m => m.ToUpperInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            : "ANY";

        return $"{methods} {pattern}";
    }

    private readonly record struct FeatureReference(string FeatureName, string Source);
}
