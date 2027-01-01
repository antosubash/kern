using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;

namespace Kern.Core.OpenApi;

/// <summary>
/// Tracks OpenAPI document names explicitly registered via <see cref="KernOpenApiExtensions.AddKernOpenApi(IServiceCollection, KernOpenApiOptions, string?)"/>.
/// </summary>
public sealed record KernOpenApiRegisteredDocument(string Name);

/// <summary>
/// Dependency injection and endpoint mapping extensions for Kern OpenAPI support.
/// </summary>
public static class KernOpenApiExtensions
{
    public const string MediaType = "application/json; charset=utf-8";

    /// <summary>
    /// Registers ASP.NET Core OpenAPI document generation with Kern's built-in transformers.
    /// </summary>
    public static IServiceCollection AddKernOpenApi(
        this IServiceCollection services,
        Action<KernOpenApiOptions>? configure = null,
        string? defaultTitle = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernOpenApiOptions options = new();
        configure?.Invoke(options);
        KernOpenApiValidator.Validate(options);

        return services.AddKernOpenApi(options, defaultTitle);
    }

    /// <summary>
    /// Registers ASP.NET Core OpenAPI document generation using an existing validated <see cref="KernOpenApiOptions"/> instance.
    /// </summary>
    public static IServiceCollection AddKernOpenApi(
        this IServiceCollection services,
        KernOpenApiOptions options,
        string? defaultTitle = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        KernOpenApiValidator.Validate(options);

        string resolvedTitle = string.IsNullOrWhiteSpace(defaultTitle) ? "API" : defaultTitle;

        services.TryAddSingleton(options);

        RegisterDocument(
            services,
            options,
            options.DocumentName,
            options.DocumentPath.Trim(),
            options.ResolveNormalizedRoutePrefix(),
            options.ApiVersion?.Trim(),
            options.Title ?? resolvedTitle,
            options.Version,
            options.Description);

        foreach (KernOpenApiDocumentOptions extra in options.AdditionalDocuments)
        {
            RegisterDocument(
                services,
                options,
                extra.DocumentName.Trim(),
                extra.DocumentPath.Trim(),
                KernOpenApiOptions.NormalizeRoutePrefix(extra.RoutePrefix),
                extra.ApiVersion?.Trim(),
                extra.Title ?? options.Title ?? resolvedTitle,
                extra.Version,
                extra.Description ?? options.Description);
        }

        return services;
    }

    private static void RegisterDocument(
        IServiceCollection services,
        KernOpenApiOptions rootOptions,
        string documentName,
        string normalizedDocumentPath,
        string normalizedPrefix,
        string? apiVersion,
        string resolvedTitle,
        string version,
        string? description)
    {
        KernOpenApiOptions docOptions = new()
        {
            DocumentName = documentName,
            DocumentPath = normalizedDocumentPath,
            RoutePrefix = normalizedPrefix,
            ApiVersion = apiVersion,
            Title = resolvedTitle,
            Version = version,
            Description = description,
            BearerSchemeName = rootOptions.BearerSchemeName,
            SpecVersion = rootOptions.SpecVersion,
            EnableSometimesTransformer = rootOptions.EnableSometimesTransformer,
            EnableValidationProblemTransformer = rootOptions.EnableValidationProblemTransformer,
            EnableSecuritySchemeTransformer = rootOptions.EnableSecuritySchemeTransformer,
            EnableKernResponseTransformers = rootOptions.EnableKernResponseTransformers,
        };

        services.AddSingleton(new KernOpenApiRegisteredDocument(documentName));
        services.AddOpenApi(documentName, openApi =>
        {
            openApi.OpenApiVersion = rootOptions.SpecVersion;
            openApi.ShouldInclude = apiDescription =>
                ShouldIncludeEndpoint(apiDescription, normalizedPrefix, normalizedDocumentPath, apiVersion);

            openApi.AddDocumentTransformer(new KernOpenApiDocumentTransformer(docOptions, resolvedTitle));

            if (rootOptions.EnableSometimesTransformer)
            {
                openApi.AddSchemaTransformer<SometimesSchemaTransformer>();
            }

            if (rootOptions.EnableValidationProblemTransformer)
            {
                openApi.AddSchemaTransformer<ValidationProblemDetailsSchemaTransformer>();
            }

            if (rootOptions.EnableSecuritySchemeTransformer)
            {
                openApi.AddOperationTransformer(new BearerSecurityOperationTransformer(docOptions));
            }

            if (rootOptions.EnableValidationProblemTransformer || rootOptions.EnableKernResponseTransformers)
            {
                openApi.AddOperationTransformer(new KernResponseOperationTransformer(docOptions));
            }

            rootOptions.ConfigureOpenApi?.Invoke(openApi);
        });
    }

    /// <summary>
    /// Maps all configured OpenAPI document endpoints if allowed in the current environment.
    /// Fails closed in Production unless <see cref="KernOpenApiOptions.ExposeInProduction"/> is
    /// <see langword="true"/> or <see cref="KernOpenApiOptions.RequireAuthorizationPolicy"/> is configured.
    /// </summary>
    public static IEndpointConventionBuilder? MapKernOpenApi(
        this IEndpointRouteBuilder endpoints,
        KernOpenApiOptions options,
        IHostEnvironment? environment = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(options);

        IHostEnvironment? resolvedEnvironment = environment ?? endpoints.ServiceProvider.GetService<IHostEnvironment>();
        if (!options.ShouldExposeEndpoint(resolvedEnvironment))
        {
            return null;
        }

        IEndpointConventionBuilder primary = MapSingleDocument(
            endpoints,
            options.DocumentName,
            options.DocumentPath.Trim(),
            options.SpecVersion,
            options.RequireAuthorizationPolicy);

        foreach (KernOpenApiDocumentOptions extra in options.AdditionalDocuments)
        {
            _ = MapSingleDocument(
                endpoints,
                extra.DocumentName.Trim(),
                extra.DocumentPath.Trim(),
                options.SpecVersion,
                options.RequireAuthorizationPolicy);
        }

        return primary;
    }

    private static IEndpointConventionBuilder MapSingleDocument(
        IEndpointRouteBuilder endpoints,
        string documentName,
        string documentPath,
        OpenApiSpecVersion specVersion,
        string? authorizationPolicy)
    {
        IEndpointConventionBuilder builder;
        if (documentPath.Contains("{documentName}", StringComparison.OrdinalIgnoreCase))
        {
            builder = endpoints.MapOpenApi(documentPath);
        }
        else
        {
            builder = endpoints.MapGet(
                documentPath,
                async (IServiceProvider services, CancellationToken cancellationToken) =>
                {
                    IOpenApiDocumentProvider? provider =
                        services.GetKeyedService<IOpenApiDocumentProvider>(documentName);
                    if (provider is null)
                    {
                        return Results.NotFound();
                    }

                    OpenApiDocument document = await provider.GetOpenApiDocumentAsync(cancellationToken);
                    string json = OpenApiDeterministicSerializer.Serialize(document, specVersion);
                    return Results.Text(json, MediaType);
                })
                .WithName($"kern.openapi.{documentName}")
                .ExcludeFromDescription();
        }

        if (!string.IsNullOrWhiteSpace(authorizationPolicy))
        {
            builder.RequireAuthorization(authorizationPolicy);
        }

        return builder;
    }

    /// <summary>
    /// Generates the canonical deterministic JSON representation of the requested OpenAPI document.
    /// </summary>
    public static async Task<string?> ExportDeterministicJsonAsync(
        IServiceProvider services,
        string? documentName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernOpenApiOptions? options = services.GetService<KernOpenApiOptions>();
        string resolvedName = string.IsNullOrWhiteSpace(documentName)
            ? options?.DocumentName ?? KernOpenApiOptions.DefaultDocumentName
            : documentName;
        OpenApiSpecVersion specVersion = options?.SpecVersion ?? OpenApiSpecVersion.OpenApi3_1;

        bool isRegistered = services.GetServices<KernOpenApiRegisteredDocument>()
            .Any(d => string.Equals(d.Name, resolvedName, StringComparison.Ordinal));
        if (!isRegistered)
        {
            return null;
        }

        IOpenApiDocumentProvider? provider = services.GetKeyedService<IOpenApiDocumentProvider>(resolvedName);
        if (provider is null)
        {
            return null;
        }

        OpenApiDocument document = await provider.GetOpenApiDocumentAsync(cancellationToken);
        return OpenApiDeterministicSerializer.Serialize(document, specVersion);
    }

    internal static bool ShouldIncludeEndpoint(
        ApiDescription description,
        string normalizedRoutePrefix,
        string normalizedDocumentPath,
        string? apiVersion = null)
    {
        if (!string.IsNullOrWhiteSpace(apiVersion))
        {
            IList<object>? metadata = description.ActionDescriptor?.EndpointMetadata;
            Kern.Core.Routing.KernApiVersionMetadata? versionMetadata = metadata?
                .OfType<Kern.Core.Routing.KernApiVersionMetadata>()
                .LastOrDefault();
            if (versionMetadata is null
                || !string.Equals(versionMetadata.Version, apiVersion, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        string rawRelativePath = description.RelativePath ?? string.Empty;
        int queryIndex = rawRelativePath.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            rawRelativePath = rawRelativePath[..queryIndex];
        }

        string path = rawRelativePath.StartsWith('/', StringComparison.Ordinal)
            ? rawRelativePath
            : "/" + rawRelativePath;

        if (string.Equals(path, normalizedDocumentPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(normalizedRoutePrefix, "/", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(path, normalizedRoutePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return path.StartsWith(normalizedRoutePrefix, StringComparison.OrdinalIgnoreCase)
            && path.Length > normalizedRoutePrefix.Length
            && path[normalizedRoutePrefix.Length] == '/';
    }
}
