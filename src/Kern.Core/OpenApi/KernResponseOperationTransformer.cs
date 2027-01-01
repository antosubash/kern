using Kern.Core.Idempotency;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Kern.Core.OpenApi;

/// <summary>
/// Documents standard Kern HTTP responses:
/// <list type="bullet">
///   <item><description><c>400 Bad Request</c> with <c>ValidationProblemDetails</c> for endpoints accepting validated inputs.</description></item>
///   <item><description><c>429 Too Many Requests</c> with <c>Retry-After</c> for rate-limited endpoints.</description></item>
///   <item><description><c>409 Conflict</c>, <c>422 Unprocessable Entity</c>, and <c>Idempotency-Key</c> header for idempotent endpoints.</description></item>
/// </list>
/// </summary>
public sealed class KernResponseOperationTransformer : IOpenApiOperationTransformer
{
    private readonly KernOpenApiOptions _options;

    public KernResponseOperationTransformer(KernOpenApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);

        IList<object> metadata = context.Description.ActionDescriptor.EndpointMetadata;
        operation.Responses ??= [];

        Kern.Core.Routing.KernApiVersionMetadata? versionMetadata = metadata
            .OfType<Kern.Core.Routing.KernApiVersionMetadata>()
            .LastOrDefault();
        if (versionMetadata is { IsDeprecated: true })
        {
            operation.Deprecated = true;
        }

        if (_options.EnableValidationProblemTransformer
            && context.Document is not null
            && ShouldDocumentValidationProblem(context, metadata))
        {
            ValidationProblemDetailsSchemaTransformer.EnsureComponentSchema(context.Document);
            operation.Responses.TryAdd("400", CreateValidationProblemResponse(context.Document));
        }

        if (_options.EnableKernResponseTransformers)
        {
            if (IsRateLimited(metadata))
            {
                operation.Responses.TryAdd("429", CreateRateLimitedResponse());
            }

            KernIdempotencyMetadata? idempotencyMetadata = metadata.OfType<KernIdempotencyMetadata>().LastOrDefault();
            if (idempotencyMetadata is not null)
            {
                AddIdempotencyDocumentation(operation, context, idempotencyMetadata);
            }
        }

        return Task.CompletedTask;
    }

    private static bool ShouldDocumentValidationProblem(
        OpenApiOperationTransformerContext context,
        IList<object> metadata)
    {
        if (metadata.OfType<IProducesResponseTypeMetadata>().Any(static p => p.StatusCode == StatusCodes.Status400BadRequest))
        {
            return true;
        }

        return context.Description.ParameterDescriptions.Count > 0;
    }

    private static bool IsRateLimited(IList<object> metadata)
    {
        bool enabled = false;
        foreach (object item in metadata)
        {
            if (item is EnableRateLimitingAttribute)
            {
                enabled = true;
            }
            else if (item is DisableRateLimitingAttribute)
            {
                enabled = false;
            }
        }

        return enabled;
    }

    private static OpenApiResponse CreateValidationProblemResponse(OpenApiDocument document) =>
        new()
        {
            Description = "Bad Request — input failed validation.",
            Content = new Dictionary<string, IOpenApiMediaType>(StringComparer.Ordinal)
            {
                ["application/problem+json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference(
                        ValidationProblemDetailsSchemaTransformer.ComponentSchemaId,
                        document),
                },
            },
        };

    private static OpenApiResponse CreateRateLimitedResponse() =>
        new()
        {
            Description = "Too Many Requests — rate limit exceeded.",
            Headers = new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal)
            {
                ["Retry-After"] = new OpenApiHeader
                {
                    Description = "Seconds to wait before retrying the request.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
                },
            },
            Content = new Dictionary<string, IOpenApiMediaType>(StringComparer.Ordinal)
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                        {
                            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String },
                            ["retryAfterSeconds"] = new OpenApiSchema
                            {
                                Type = JsonSchemaType.Integer,
                                Format = "int32",
                            },
                        },
                        Required = new SortedSet<string>(StringComparer.Ordinal) { "error", "retryAfterSeconds" },
                    },
                },
            },
        };

    private static void AddIdempotencyDocumentation(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        KernIdempotencyMetadata metadata)
    {
        KernIdempotencyOptions? idempotencyOptions = context.ApplicationServices.GetService<KernIdempotencyOptions>();
        string headerName = idempotencyOptions?.HeaderName ?? IdempotencyDefaults.HeaderName;
        bool required = metadata.RequiredOverride ?? idempotencyOptions?.RequiredByDefault ?? false;

        operation.Parameters ??= [];
        bool alreadyDeclared = operation.Parameters.Any(p =>
            p.In == ParameterLocation.Header
            && string.Equals(p.Name, headerName, StringComparison.OrdinalIgnoreCase));

        if (!alreadyDeclared)
        {
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = headerName,
                In = ParameterLocation.Header,
                Required = required,
                Description = "Optional unique key ensuring safe retries for unsafe HTTP methods.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            });
        }

        operation.Responses ??= [];
        operation.Responses.TryAdd("409", CreateErrorJsonResponse(
            "Conflict — a request with the same Idempotency-Key is already in progress."));
        operation.Responses.TryAdd("422", CreateErrorJsonResponse(
            "Unprocessable Entity — Idempotency-Key was reused with a different request payload."));
    }

    private static OpenApiResponse CreateErrorJsonResponse(string description) =>
        new()
        {
            Description = description,
            Content = new Dictionary<string, IOpenApiMediaType>(StringComparer.Ordinal)
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                        {
                            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String },
                        },
                        Required = new SortedSet<string>(StringComparer.Ordinal) { "error" },
                    },
                },
            },
        };
}
