using Microsoft.AspNetCore.Builder;

namespace Kern.Core.OpenApi;

/// <summary>
/// Endpoint metadata declaring explicit bearer token scopes for OpenAPI security documentation.
/// </summary>
public sealed record KernOpenApiScopesMetadata(
    IReadOnlyList<string> Scopes,
    bool RequireBearerOnly = false);

/// <summary>
/// Endpoint metadata opting a specific API route out of <c>Kern.Verify</c>'s OpenAPI response verification check.
/// </summary>
public sealed record KernOpenApiExcludeFromResponseVerificationMetadata(string Reason);

/// <summary>
/// Minimal API route builder extensions for OpenAPI metadata annotations.
/// </summary>
public static class KernOpenApiEndpointMetadataExtensions
{
    /// <summary>
    /// Declares required API bearer token scopes for OpenAPI documentation on the endpoint or route group.
    /// </summary>
    public static TBuilder WithOpenApiScopes<TBuilder>(
        this TBuilder builder,
        params string[] scopes)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(scopes);
        if (scopes.Length == 0)
        {
            throw new ArgumentException("At least one OpenAPI scope must be specified.", nameof(scopes));
        }

        string[] validated = new string[scopes.Length];
        for (int i = 0; i < scopes.Length; i++)
        {
            string scope = scopes[i];
            if (string.IsNullOrWhiteSpace(scope)
                || scope.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            {
                throw new ArgumentException(
                    "Each OpenAPI scope must be non-empty without whitespace or control characters.",
                    nameof(scopes));
            }

            validated[i] = scope;
        }

        return builder.WithMetadata(new KernOpenApiScopesMetadata(validated));
    }

    /// <summary>
    /// Explicitly opts an API endpoint out of the <c>framework:openapi-responses</c> verification check.
    /// </summary>
    public static TBuilder ExcludeFromOpenApiResponseVerification<TBuilder>(
        this TBuilder builder,
        string reason)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        return builder.WithMetadata(new KernOpenApiExcludeFromResponseVerificationMetadata(reason.Trim()));
    }
}
