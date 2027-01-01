using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;

namespace Kern.Core.OpenApi;

/// <summary>
/// Configuration for <see cref="KernOpenApiPackage"/> and <see cref="KernOpenApiExtensions.AddKernOpenApi(Microsoft.Extensions.DependencyInjection.IServiceCollection, Action{KernOpenApiOptions}?, string?)"/>.
/// Fail-closed by default in Production: the HTTP endpoint is not mapped unless <see cref="ExposeInProduction"/>
/// is <see langword="true"/> or <see cref="RequireAuthorizationPolicy"/> is configured.
/// </summary>
public sealed class KernOpenApiOptions
{
    public const string DefaultDocumentName = "v1";
    public const string DefaultDocumentPath = "/openapi/v1.json";
    public const string DefaultRoutePrefix = "/api";
    public const string DefaultVersion = "1.0.0";
    public const string DefaultBearerSchemeName = "Bearer";

    public string DocumentName { get; set; } = DefaultDocumentName;

    public string DocumentPath { get; set; } = DefaultDocumentPath;

    public string RoutePrefix { get; set; } = DefaultRoutePrefix;

    /// <summary>
    /// Optional API version token (e.g. <c>"v1"</c>) restricting this document to endpoints tagged
    /// with matching <see cref="Kern.Core.Routing.KernApiVersionMetadata"/>.
    /// </summary>
    public string? ApiVersion { get; set; }

    /// <summary>
    /// When <see langword="false"/> (default), the document HTTP endpoint is not exposed in the
    /// Production environment unless <see cref="RequireAuthorizationPolicy"/> is also configured.
    /// </summary>
    public bool ExposeInProduction { get; set; }

    /// <summary>
    /// Optional ASP.NET Core authorization policy required to access the OpenAPI document endpoint.
    /// Setting this policy also allows exposure in Production.
    /// </summary>
    public string? RequireAuthorizationPolicy { get; set; }

    public string? Title { get; set; }

    public string Version { get; set; } = DefaultVersion;

    public string? Description { get; set; }

    public string BearerSchemeName { get; set; } = DefaultBearerSchemeName;

    public OpenApiSpecVersion SpecVersion { get; set; } = OpenApiSpecVersion.OpenApi3_1;

    public bool EnableSometimesTransformer { get; set; } = true;

    public bool EnableValidationProblemTransformer { get; set; } = true;

    public bool EnableSecuritySchemeTransformer { get; set; } = true;

    public bool EnableKernResponseTransformers { get; set; } = true;

    /// <summary>
    /// Additional OpenAPI documents (for example, per-API-version documents like <c>v2</c>) sharing
    /// this package's security, transformer, and Production fail-closed policy.
    /// </summary>
    public IList<KernOpenApiDocumentOptions> AdditionalDocuments { get; } = [];

    /// <summary>
    /// Registers an additional OpenAPI document (e.g. <c>"v2"</c>) alongside the primary document.
    /// </summary>
    public KernOpenApiOptions AddDocument(
        string documentName,
        Action<KernOpenApiDocumentOptions>? configure = null)
    {
        KernOpenApiDocumentOptions doc = new()
        {
            DocumentName = documentName ?? string.Empty,
            DocumentPath = string.IsNullOrWhiteSpace(documentName)
                ? string.Empty
                : $"/openapi/{documentName.Trim()}.json",
            RoutePrefix = RoutePrefix,
            Title = Title,
            Version = Version,
            Description = Description,
        };
        configure?.Invoke(doc);
        AdditionalDocuments.Add(doc);
        return this;
    }

    /// <summary>
    /// Escape hatch for customizing the underlying ASP.NET Core <see cref="OpenApiOptions"/> (Rule 8).
    /// </summary>
    public Action<OpenApiOptions>? ConfigureOpenApi { get; set; }

    /// <summary>
    /// Determines whether the HTTP endpoint serving the OpenAPI document should be mapped in the
    /// given <paramref name="environment"/>. Always fails closed in Production unless explicitly opted in.
    /// </summary>
    public bool ShouldExposeEndpoint(IHostEnvironment? environment)
    {
        if (environment is not null && environment.IsProduction())
        {
            return ExposeInProduction || !string.IsNullOrWhiteSpace(RequireAuthorizationPolicy);
        }

        return true;
    }

    public string ResolveNormalizedRoutePrefix() => NormalizeRoutePrefix(RoutePrefix);

    internal static string NormalizeRoutePrefix(string routePrefix)
    {
        string trimmed = routePrefix.Trim();
        if (trimmed.Length > 1 && trimmed.EndsWith('/', StringComparison.Ordinal))
        {
            return trimmed.TrimEnd('/');
        }

        return trimmed;
    }
}

/// <summary>
/// Configuration for an additional OpenAPI document registered via <see cref="KernOpenApiOptions.AddDocument"/>.
/// </summary>
public sealed class KernOpenApiDocumentOptions
{
    public string DocumentName { get; set; } = string.Empty;

    public string DocumentPath { get; set; } = string.Empty;

    public string RoutePrefix { get; set; } = KernOpenApiOptions.DefaultRoutePrefix;

    public string? ApiVersion { get; set; }

    public string? Title { get; set; }

    public string Version { get; set; } = KernOpenApiOptions.DefaultVersion;

    public string? Description { get; set; }
}
