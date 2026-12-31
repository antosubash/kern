using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Core.Permissions;

/// <summary>
/// Validates at startup that every permission referenced by endpoint <c>.RequirePermission(...)</c>
/// metadata is explicitly declared in <see cref="KernPermissionsOptions"/> (Rules 10 &amp; 11).
/// </summary>
public static class KernPermissionsStartupValidator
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
        List<PermissionReference> references = [];
        CollectEndpointPermissionReferences(((IEndpointRouteBuilder)app).DataSources, references, errors);

        if (references.Count == 0)
        {
            return errors;
        }

        KernPermissionsOptions? options = app.Services.GetService<KernPermissionsOptions>();
        if (options is null)
        {
            foreach (PermissionReference reference in references)
            {
                errors.Add(
                    $"Permission '{reference.Permission.Name}' referenced by {reference.Source} cannot be resolved because permissions are not registered.");
            }

            return errors;
        }

        foreach (PermissionReference reference in references)
        {
            if (!options.IsDeclared(reference.Permission))
            {
                errors.Add(
                    $"Permission '{reference.Permission.Name}' referenced by {reference.Source} is not declared in KernPermissionsOptions.");
            }
        }

        return errors;
    }

    private static void CollectEndpointPermissionReferences(
        IEnumerable<EndpointDataSource> roots,
        List<PermissionReference> references,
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

                IReadOnlyList<PermissionRequirementMetadata> requirements =
                    routeEndpoint.Metadata.GetOrderedMetadata<PermissionRequirementMetadata>();
                if (requirements.Count == 0)
                {
                    continue;
                }

                string endpointLabel = FormatEndpointLabel(routeEndpoint);
                foreach (PermissionRequirementMetadata requirement in requirements)
                {
                    foreach (KernPermission permission in requirement.Permissions)
                    {
                        string? nameError = null;
                        if (permission.IsEmpty || !KernPermissionValidation.TryValidatePermissionName(permission.Name, out nameError))
                        {
                            string invalidKey = $"invalid:{endpointLabel}:{permission.Name}";
                            if (seen.Add(invalidKey))
                            {
                                errors.Add(
                                    $"Endpoint {endpointLabel} has an invalid permission: {nameError ?? "empty handle."}");
                            }

                            continue;
                        }

                        string dedupKey = $"{endpointLabel}|{permission.Name}";
                        if (seen.Add(dedupKey))
                        {
                            references.Add(new PermissionReference(permission, endpointLabel));
                        }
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

    private readonly record struct PermissionReference(KernPermission Permission, string Source);
}
