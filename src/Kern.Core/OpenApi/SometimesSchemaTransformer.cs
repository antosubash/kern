using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Kern.Core.OpenApi;

/// <summary>
/// Inlines <see cref="Sometimes{T}"/> properties as their inner <c>T</c> schema (preserving
/// per-property nullability and validation attributes) and excludes all <see cref="Sometimes{T}"/>
/// properties from the parent object's <c>required</c> list.
/// </summary>
public sealed class SometimesSchemaTransformer : IOpenApiSchemaTransformer
{
    public async Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(context);

        Type type = context.JsonTypeInfo.Type;
        if (IsSometimesType(type))
        {
            OpenApiSchema unwrapped = await BuildUnwrappedSchemaAsync(
                type.GetGenericArguments()[0],
                context.JsonPropertyInfo,
                context,
                cancellationToken);

            CopySchema(unwrapped, schema);
            return;
        }

        if (context.JsonTypeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (JsonPropertyInfo property in context.JsonTypeInfo.Properties)
        {
            if (!IsSometimesType(property.PropertyType))
            {
                continue;
            }

            schema.Required?.Remove(property.Name);

            schema.Properties ??= new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal);
            OpenApiSchema unwrappedProperty = await BuildUnwrappedSchemaAsync(
                property.PropertyType.GetGenericArguments()[0],
                property,
                context,
                cancellationToken);

            schema.Properties[property.Name] = unwrappedProperty;
        }
    }

    internal static bool IsSometimesType(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Sometimes<>);

    private static async Task<OpenApiSchema> BuildUnwrappedSchemaAsync(
        Type innerType,
        JsonPropertyInfo? jsonPropertyInfo,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        OpenApiSchema innerSchema = await context.GetOrCreateSchemaAsync(
            innerType,
            parameterDescription: null,
            cancellationToken);

        OpenApiSchema result = new();
        CopySchema(innerSchema, result);

        if (IsInnerTypeNullable(jsonPropertyInfo, innerType))
        {
            result.Type = result.Type.HasValue
                ? result.Type.Value | JsonSchemaType.Null
                : JsonSchemaType.Null;
        }

        ApplyDataAnnotationsIfMissing(result, jsonPropertyInfo?.AttributeProvider);
        return result;
    }

    private static bool IsInnerTypeNullable(JsonPropertyInfo? jsonPropertyInfo, Type innerType)
    {
        if (Nullable.GetUnderlyingType(innerType) is not null)
        {
            return true;
        }

        if (innerType.IsValueType)
        {
            return false;
        }

        if (jsonPropertyInfo?.AttributeProvider is not PropertyInfo propertyInfo)
        {
            return false;
        }

        NullabilityInfoContext nullabilityContext = new();
        NullabilityInfo info = nullabilityContext.Create(propertyInfo);
        return info.GenericTypeArguments.Length > 0
            && info.GenericTypeArguments[0].ReadState == NullabilityState.Nullable;
    }

    private static void CopySchema(OpenApiSchema source, OpenApiSchema target)
    {
        if (ReferenceEquals(source, target))
        {
            return;
        }

        target.Type = source.Type;
        target.Format = source.Format;
        target.Title = source.Title;
        target.Description = source.Description;
        target.Default = source.Default?.DeepClone();
        target.Examples = source.Examples is null ? null : [.. source.Examples.Select(static e => e.DeepClone())];
        target.Deprecated = source.Deprecated;
        target.ReadOnly = source.ReadOnly;
        target.WriteOnly = source.WriteOnly;
        target.Enum = source.Enum is null ? null : [.. source.Enum.Select(static e => e.DeepClone())];
        if (source.Const is not null)
        {
            target.Const = source.Const;
        }

        target.Minimum = source.Minimum;
        target.Maximum = source.Maximum;
        target.ExclusiveMinimum = source.ExclusiveMinimum;
        target.ExclusiveMaximum = source.ExclusiveMaximum;
        target.MultipleOf = source.MultipleOf;
        target.MinLength = source.MinLength;
        target.MaxLength = source.MaxLength;
        target.Pattern = source.Pattern;
        target.MinItems = source.MinItems;
        target.MaxItems = source.MaxItems;
        target.UniqueItems = source.UniqueItems;
        target.MinProperties = source.MinProperties;
        target.MaxProperties = source.MaxProperties;
        target.Items = source.Items;
        target.Properties = source.Properties is null
            ? null
            : new Dictionary<string, IOpenApiSchema>(source.Properties, StringComparer.Ordinal);
        target.Required = source.Required is null
            ? null
            : new SortedSet<string>(source.Required, StringComparer.Ordinal);
        target.AdditionalProperties = source.AdditionalProperties;
        target.AdditionalPropertiesAllowed = source.AdditionalPropertiesAllowed;
        target.AllOf = source.AllOf is null ? null : [.. source.AllOf];
        target.AnyOf = source.AnyOf is null ? null : [.. source.AnyOf];
        target.OneOf = source.OneOf is null ? null : [.. source.OneOf];
        target.Not = source.Not;
    }

    private static void ApplyDataAnnotationsIfMissing(OpenApiSchema schema, ICustomAttributeProvider? attributeProvider)
    {
        if (attributeProvider is null)
        {
            return;
        }

        object[] attributes = attributeProvider.GetCustomAttributes(inherit: true);
        foreach (object attribute in attributes)
        {
            switch (attribute)
            {
                case StringLengthAttribute stringLength:
                    schema.MaxLength ??= stringLength.MaximumLength;
                    if (stringLength.MinimumLength > 0)
                    {
                        schema.MinLength ??= stringLength.MinimumLength;
                    }

                    break;
                case MinLengthAttribute minLength:
                    schema.MinLength ??= minLength.Length;
                    break;
                case MaxLengthAttribute maxLength:
                    schema.MaxLength ??= maxLength.Length;
                    break;
                case RegularExpressionAttribute regex:
                    schema.Pattern ??= regex.Pattern;
                    break;
                case RangeAttribute range:
                    schema.Minimum ??= Convert.ToString(range.Minimum, CultureInfo.InvariantCulture);
                    schema.Maximum ??= Convert.ToString(range.Maximum, CultureInfo.InvariantCulture);
                    break;
            }
        }
    }
}
