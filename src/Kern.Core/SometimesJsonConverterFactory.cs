using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Kern.Core;

/// <summary>
/// <see cref="JsonConverterFactory"/> that deserializes omitted properties as absent
/// (<see cref="Sometimes{T}.IsPresent"/> == <see langword="false"/>), explicit JSON
/// <see langword="null"/> as present (<see cref="Sometimes{T}.IsPresent"/> == <see langword="true"/>)
/// for nullable/reference types (and rejects it with <see cref="JsonException"/> for non-nullable value types),
/// and omits absent properties during serialization.
/// </summary>
public sealed class SometimesJsonConverterFactory : JsonConverterFactory
{
    public static void Configure(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        foreach (JsonConverter converter in options.Converters)
        {
            if (converter is SometimesJsonConverterFactory)
            {
                return;
            }
        }

        options.Converters.Add(new SometimesJsonConverterFactory());

        // Preserve any already-configured resolvers (including source-generated contexts) while
        // adding a modifier that omits absent Sometimes<T> properties on serialization.
        if (options.TypeInfoResolverChain.Count == 0)
        {
            options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        }

        for (int i = 0; i < options.TypeInfoResolverChain.Count; i++)
        {
            options.TypeInfoResolverChain[i] = options.TypeInfoResolverChain[i].WithAddedModifier(OmitAbsentSometimesProperties);
        }
    }

    public static bool IsSometimesType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Sometimes<>);
    }

    public override bool CanConvert(Type typeToConvert)
    {
        ArgumentNullException.ThrowIfNull(typeToConvert);
        return IsSometimesType(typeToConvert);
    }

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(typeToConvert);
        ArgumentNullException.ThrowIfNull(options);

        Type innerType = typeToConvert.GetGenericArguments()[0];
        Type converterType = typeof(SometimesJsonConverter<>).MakeGenericType(innerType);
        return (JsonConverter)Activator.CreateInstance(converterType)!;
    }

    private static void OmitAbsentSometimesProperties(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            if (!IsSometimesType(property.PropertyType))
            {
                continue;
            }

            Func<object, object?>? getter = property.Get;
            if (getter is null)
            {
                continue;
            }

            Func<object, object?, bool>? existingShouldSerialize = property.ShouldSerialize;
            property.ShouldSerialize = existingShouldSerialize is null
                ? (parent, value) => IsPropertyPresent(parent, value, getter)
                : (parent, value) => IsPropertyPresent(parent, value, getter) && existingShouldSerialize(parent, value);
        }
    }

    private static bool IsPropertyPresent(object parent, object? value, Func<object, object?> getter)
    {
        if (value is ISometimes sometimes)
        {
            return sometimes.IsPresent;
        }

        return getter(parent) is ISometimes fallback && fallback.IsPresent;
    }

    private sealed class SometimesJsonConverter<T> : JsonConverter<Sometimes<T>>
    {
        private static readonly bool _allowsNull =
            !typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) is not null;

        // Required so explicit JSON null invokes Read() and sets IsPresent = true (or throws for non-nullable value types).
        public override bool HandleNull => true;

        public override Sometimes<T> Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                if (!_allowsNull)
                {
                    throw new JsonException($"Cannot assign null to non-nullable Sometimes<{typeof(T).Name}>.");
                }

                return new Sometimes<T>(default!);
            }

            T value = JsonSerializer.Deserialize<T>(ref reader, options)!;
            return new Sometimes<T>(value);
        }

        public override void Write(
            Utf8JsonWriter writer,
            Sometimes<T> value,
            JsonSerializerOptions options)
        {
            if (!value.IsPresent)
            {
                writer.WriteNullValue();
                return;
            }

            if (value.Value is null)
            {
                writer.WriteNullValue();
                return;
            }

            JsonSerializer.Serialize(writer, value.Value, options);
        }
    }
}
