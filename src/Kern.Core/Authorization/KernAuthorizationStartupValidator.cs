using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kern.Core.Authorization;

/// <summary>
/// Validates at startup that every authorization policy referenced by endpoint metadata or
/// <see cref="KernAuthorizationOptions.RequiredPolicies"/> is valid and registered.
/// </summary>
public static class KernAuthorizationStartupValidator
{
    public static void Validate(WebApplication app, KernAuthorizationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        IReadOnlyList<string> errors = CollectErrors(app, options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static IReadOnlyList<string> CollectErrors(
        WebApplication app,
        KernAuthorizationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        List<string> errors = [];
        List<PolicyReference> references = [];

        CollectEndpointPolicyReferences(((IEndpointRouteBuilder)app).DataSources, references, errors);

        if (options is not null)
        {
            for (int index = 0; index < options.RequiredPolicies.Count; index++)
            {
                string? policyName = options.RequiredPolicies[index];
                if (!KernAuthorizationValidation.TryValidatePolicyName(policyName, out string? nameError))
                {
                    errors.Add($"Authorization.RequiredPolicies[{index}]: {nameError}");
                    continue;
                }

                references.Add(new PolicyReference(policyName!, $"Authorization.RequiredPolicies[{index}]"));
            }
        }

        if (references.Count == 0)
        {
            return errors;
        }

        IAuthorizationPolicyProvider? policyProvider = app.Services.GetService<IAuthorizationPolicyProvider>();
        if (policyProvider is null)
        {
            foreach (PolicyReference reference in references)
            {
                errors.Add(
                    $"Authorization policy '{reference.PolicyName}' referenced by {reference.Source} cannot be resolved because authorization services are not registered.");
            }

            return errors;
        }

        if (policyProvider is DefaultAuthorizationPolicyProvider or Permissions.KernPermissionPolicyProvider)
        {
            AuthorizationOptions authOptions = app.Services.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
            foreach (PolicyReference reference in references)
            {
                if (Permissions.KernPermissionPolicyName.IsPermissionPolicyName(reference.PolicyName))
                {
                    continue;
                }

                if (authOptions.GetPolicy(reference.PolicyName) is null)
                {
                    errors.Add(
                        $"Authorization policy '{reference.PolicyName}' referenced by {reference.Source} is not registered.");
                }
            }
        }

        return errors;
    }

    internal static void ValidateOptions(KernAuthorizationOptions options, List<string> errors)
    {
        for (int index = 0; index < options.RequiredPolicies.Count; index++)
        {
            string? policyName = options.RequiredPolicies[index];
            if (!KernAuthorizationValidation.TryValidatePolicyName(policyName, out string? nameError))
            {
                errors.Add($"Authorization.RequiredPolicies[{index}]: {nameError}");
            }
        }
    }

    private static void CollectEndpointPolicyReferences(
        IEnumerable<EndpointDataSource> roots,
        List<PolicyReference> references,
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

                IReadOnlyList<IAuthorizeData> authorizeData = routeEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
                if (authorizeData.Count == 0)
                {
                    continue;
                }

                string endpointLabel = FormatEndpointLabel(routeEndpoint);
                foreach (IAuthorizeData entry in authorizeData)
                {
                    if (entry.Policy is null)
                    {
                        continue;
                    }

                    if (!KernAuthorizationValidation.TryValidatePolicyName(entry.Policy, out string? nameError))
                    {
                        string invalidKey = $"invalid:{endpointLabel}:{entry.Policy}";
                        if (seen.Add(invalidKey))
                        {
                            errors.Add($"Endpoint {endpointLabel} has an invalid authorization policy name: {nameError}");
                        }

                        continue;
                    }

                    string dedupKey = $"{endpointLabel}|{entry.Policy}";
                    if (seen.Add(dedupKey))
                    {
                        references.Add(new PolicyReference(entry.Policy, endpointLabel));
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

    private readonly record struct PolicyReference(string PolicyName, string Source);
}
