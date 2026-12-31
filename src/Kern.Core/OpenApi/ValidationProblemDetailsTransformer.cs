using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Kern.Core.OpenApi;

/// <summary>
/// Normalizes the <see cref="HttpValidationProblemDetails"/> / <c>ValidationProblemDetails</c> schema
/// to match RFC 9457 / ASP.NET Core validation error payloads.
/// </summary>
public sealed class ValidationProblemDetailsSchemaTransformer : IOpenApiSchemaTransformer
{
    public const string ComponentSchemaId = "ValidationProblemDetails";

    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(context);

        Type type = context.JsonTypeInfo.Type;
        if (type == typeof(HttpValidationProblemDetails)
            || string.Equals(type.Name, ComponentSchemaId, StringComparison.Ordinal))
        {
            PopulateValidationProblemSchema(schema);
        }

        return Task.CompletedTask;
    }

    internal static void EnsureComponentSchema(OpenApiDocument document)
    {
        document.Components ??= new OpenApiComponents();
        document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal);

        if (!document.Components.Schemas.ContainsKey(ComponentSchemaId))
        {
            OpenApiSchema schema = new();
            PopulateValidationProblemSchema(schema);
            document.Components.Schemas[ComponentSchemaId] = schema;
        }
    }

    internal static void PopulateValidationProblemSchema(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.Object;
        schema.Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
        {
            ["type"] = new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null },
            ["title"] = new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null },
            ["status"] = new OpenApiSchema { Type = JsonSchemaType.Integer | JsonSchemaType.Null, Format = "int32" },
            ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null },
            ["instance"] = new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null },
            ["errors"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                AdditionalPropertiesAllowed = true,
                AdditionalProperties = new OpenApiSchema
                {
                    Type = JsonSchemaType.Array,
                    Items = new OpenApiSchema { Type = JsonSchemaType.String },
                },
            },
        };
        schema.Required = new SortedSet<string>(StringComparer.Ordinal) { "errors" };
    }
}
