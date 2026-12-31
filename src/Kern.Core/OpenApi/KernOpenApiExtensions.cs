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
        string normalizedPrefix = options.ResolveNormalizedRoutePrefix();
        string normalizedDocumentPath = options.DocumentPath.Trim();

        services.TryAddSingleton(options);
        services.AddSingleton(new KernOpenApiRegisteredDocument(options.DocumentName));
        services.AddOpenApi(options.DocumentName, openApi =>
        {
            openApi.OpenApiVersion = options.SpecVersion;
            openApi.ShouldInclude = description => ShouldIncludeEndpoint(description, normalizedPrefix, normalizedDocumentPath);

            openApi.AddDocumentTransformer(new KernOpenApiDocumentTransformer(options, resolvedTitle));

            if (options.EnableSometimesTransformer)
            {
                openApi.AddSchemaTransformer<SometimesSchemaTransformer>();
            }

            if (options.EnableValidationProblemTransformer)
            {
                openApi.AddSchemaTransformer<ValidationProblemDetailsSchemaTransformer>();
            }

            if (options.EnableSecuritySchemeTransformer)
            {
                openApi.AddOperationTransformer(new BearerSecurityOperationTransformer(options));
            }

            if (options.EnableValidationProblemTransformer || options.EnableKernResponseTransformers)
            {
                openApi.AddOperationTransformer(new KernResponseOperationTransformer(options));
            }

            options.ConfigureOpenApi?.Invoke(openApi);
        });

        return services;
    }

    /// <summary>
    /// Maps the OpenAPI document endpoint if allowed in the current environment.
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

        string documentPath = options.DocumentPath.Trim();
        string documentName = options.DocumentName;
        OpenApiSpecVersion specVersion = options.SpecVersion;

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

        if (!string.IsNullOrWhiteSpace(options.RequireAuthorizationPolicy))
        {
            builder.RequireAuthorization(options.RequireAuthorizationPolicy);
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
        string normalizedDocumentPath)
    {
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
