using Kern.Core.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Kern.Core.OpenApi;

/// <summary>
/// Registers document metadata and the Bearer API-token security scheme on the OpenAPI document.
/// </summary>
public sealed class KernOpenApiDocumentTransformer : IOpenApiDocumentTransformer
{
    private readonly KernOpenApiOptions _options;
    private readonly string _defaultTitle;

    public KernOpenApiDocumentTransformer(KernOpenApiOptions options, string defaultTitle)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultTitle);

        _options = options;
        _defaultTitle = defaultTitle;
    }

    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(context);

        document.Info ??= new OpenApiInfo();
        document.Info.Title = _options.Title ?? _defaultTitle;
        document.Info.Version = _options.Version;
        if (_options.Description is not null)
        {
            document.Info.Description = _options.Description;
        }

        if (_options.EnableSecuritySchemeTransformer)
        {
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);
            document.Components.SecuritySchemes[_options.BearerSchemeName] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "Opaque Token",
                Description = "API bearer token sent in the Authorization header.",
            };
        }

        if (_options.EnableSometimesTransformer && document.Components?.Schemas is not null)
        {
            HashSet<string> referencedSchemaIds = CollectReferencedSchemaIds(document);
            List<string> staleSometimesSchemas = [.. document.Components.Schemas.Keys
                .Where(key => key.StartsWith("SometimesOf", StringComparison.Ordinal)
                    && !referencedSchemaIds.Contains(key))];
            foreach (string key in staleSometimesSchemas)
            {
                document.Components.Schemas.Remove(key);
            }
        }

        return Task.CompletedTask;
    }

    private static HashSet<string> CollectReferencedSchemaIds(OpenApiDocument document)
    {
        HashSet<string> referenced = new(StringComparer.Ordinal);
        HashSet<IOpenApiSchema> visited = new(ReferenceEqualityComparer.Instance);

        if (document.Paths is not null)
        {
            foreach (IOpenApiPathItem pathItem in document.Paths.Values)
            {
                if (pathItem.Operations is null)
                {
                    continue;
                }

                foreach (OpenApiOperation operation in pathItem.Operations.Values)
                {
                    if (operation.Parameters is not null)
                    {
                        foreach (IOpenApiParameter parameter in operation.Parameters)
                        {
                            CollectFromSchema(parameter.Schema, referenced, visited);
                        }
                    }

                    if (operation.RequestBody?.Content is not null)
                    {
                        foreach (IOpenApiMediaType mediaType in operation.RequestBody.Content.Values)
                        {
                            CollectFromSchema(mediaType.Schema, referenced, visited);
                        }
                    }

                    if (operation.Responses is not null)
                    {
                        foreach (IOpenApiResponse response in operation.Responses.Values)
                        {
                            if (response.Content is not null)
                            {
                                foreach (IOpenApiMediaType mediaType in response.Content.Values)
                                {
                                    CollectFromSchema(mediaType.Schema, referenced, visited);
                                }
                            }

                            if (response.Headers is not null)
                            {
                                foreach (IOpenApiHeader header in response.Headers.Values)
                                {
                                    CollectFromSchema(header.Schema, referenced, visited);
                                }
                            }
                        }
                    }
                }
            }
        }

        if (document.Components?.Schemas is not null)
        {
            foreach ((string name, IOpenApiSchema schema) in document.Components.Schemas)
            {
                if (!name.StartsWith("SometimesOf", StringComparison.Ordinal))
                {
                    CollectFromSchema(schema, referenced, visited);
                }
            }
        }

        return referenced;
    }

    private static void CollectFromSchema(
        IOpenApiSchema? schema,
        HashSet<string> referenced,
        HashSet<IOpenApiSchema> visited)
    {
        if (schema is null || !visited.Add(schema))
        {
            return;
        }

        if (schema is OpenApiSchemaReference schemaRef && !string.IsNullOrEmpty(schemaRef.Reference.Id))
        {
            referenced.Add(schemaRef.Reference.Id);
            return;
        }

        CollectFromSchema(schema.Items, referenced, visited);
        CollectFromSchema(schema.AdditionalProperties, referenced, visited);
        CollectFromSchema(schema.Not, referenced, visited);

        if (schema.Properties is not null)
        {
            foreach (IOpenApiSchema property in schema.Properties.Values)
            {
                CollectFromSchema(property, referenced, visited);
            }
        }

        if (schema.AllOf is not null)
        {
            foreach (IOpenApiSchema entry in schema.AllOf)
            {
                CollectFromSchema(entry, referenced, visited);
            }
        }

        if (schema.AnyOf is not null)
        {
            foreach (IOpenApiSchema entry in schema.AnyOf)
            {
                CollectFromSchema(entry, referenced, visited);
            }
        }

        if (schema.OneOf is not null)
        {
            foreach (IOpenApiSchema entry in schema.OneOf)
            {
                CollectFromSchema(entry, referenced, visited);
            }
        }
    }
}

/// <summary>
/// Attaches Bearer token security requirements (including any declared API token scopes)
/// and standard <c>401</c>/<c>403</c> responses to authorized operations.
/// </summary>
public sealed class BearerSecurityOperationTransformer : IOpenApiOperationTransformer
{
    private readonly KernOpenApiOptions _options;

    public BearerSecurityOperationTransformer(KernOpenApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public async Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);

        IList<object> metadata = context.Description.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<IAllowAnonymous>().Any())
        {
            return;
        }

        IReadOnlyList<IAuthorizeData> authorizeData = [.. metadata.OfType<IAuthorizeData>()];
        IReadOnlyList<KernOpenApiScopesMetadata> explicitScopes = [.. metadata.OfType<KernOpenApiScopesMetadata>()];
        if (authorizeData.Count == 0 && explicitScopes.Count == 0)
        {
            return;
        }

        SortedSet<string> scopes = new(StringComparer.Ordinal);
        bool requiresPolicyOrRole = explicitScopes.Count > 0;

        foreach (KernOpenApiScopesMetadata scopeMeta in explicitScopes)
        {
            foreach (string scope in scopeMeta.Scopes)
            {
                scopes.Add(scope);
            }
        }

        IAuthorizationPolicyProvider? policyProvider =
            context.ApplicationServices.GetService<IAuthorizationPolicyProvider>();

        foreach (IAuthorizeData auth in authorizeData)
        {
            if (!string.IsNullOrWhiteSpace(auth.Roles))
            {
                requiresPolicyOrRole = true;
            }

            if (string.IsNullOrWhiteSpace(auth.Policy) || policyProvider is null)
            {
                continue;
            }

            requiresPolicyOrRole = true;
            AuthorizationPolicy? policy = await policyProvider.GetPolicyAsync(auth.Policy);
            if (policy is null)
            {
                continue;
            }

            foreach (IAuthorizationRequirement requirement in policy.Requirements)
            {
                if (requirement is IKernScopeRequirement scopeRequirement)
                {
                    foreach (string scope in scopeRequirement.Scopes)
                    {
                        scopes.Add(scope);
                    }
                }
            }
        }

        // Inline policies passed via RequireAuthorization(policy => ...) are stored as AuthorizationPolicy metadata.
        foreach (AuthorizationPolicy inlinePolicy in metadata.OfType<AuthorizationPolicy>())
        {
            if (inlinePolicy.Requirements.Count > 0)
            {
                requiresPolicyOrRole = true;
            }

            foreach (IAuthorizationRequirement requirement in inlinePolicy.Requirements)
            {
                if (requirement is IKernScopeRequirement scopeRequirement)
                {
                    foreach (string scope in scopeRequirement.Scopes)
                    {
                        scopes.Add(scope);
                    }
                }
            }
        }

        operation.Security ??= [];
        OpenApiSecuritySchemeReference schemeReference = new(_options.BearerSchemeName, context.Document);
        OpenApiSecurityRequirement securityRequirement = new()
        {
            [schemeReference] = [.. scopes],
        };
        operation.Security.Add(securityRequirement);

        operation.Responses ??= [];
        operation.Responses.TryAdd(
            StatusCodes.Status401Unauthorized.ToString(System.Globalization.CultureInfo.InvariantCulture),
            new OpenApiResponse { Description = "Unauthorized — authentication required." });

        if (requiresPolicyOrRole)
        {
            operation.Responses.TryAdd(
                StatusCodes.Status403Forbidden.ToString(System.Globalization.CultureInfo.InvariantCulture),
                new OpenApiResponse { Description = "Forbidden — caller lacks required role, policy, or token scope." });
        }
    }
}
