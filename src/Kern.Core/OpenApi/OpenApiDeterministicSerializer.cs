using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.OpenApi;

namespace Kern.Core.OpenApi;

/// <summary>
/// Serializes an <see cref="OpenApiDocument"/> to canonical, deterministic JSON with recursively
/// sorted object keys and LF newlines for reliable CI diffing and snapshot testing.
/// </summary>
public static class OpenApiDeterministicSerializer
{
    public static string Serialize(
        OpenApiDocument document,
        OpenApiSpecVersion specVersion = OpenApiSpecVersion.OpenApi3_1)
    {
        ArgumentNullException.ThrowIfNull(document);

        StringBuilder rawBuilder = new();
        using (StringWriter stringWriter = new(rawBuilder, CultureInfo.InvariantCulture))
        {
            OpenApiJsonWriter openApiWriter = new(stringWriter);
            document.SerializeAs(specVersion, openApiWriter);
            stringWriter.Flush();
        }

        using JsonDocument parsed = JsonDocument.Parse(rawBuilder.ToString());
        using MemoryStream output = new();
        JsonWriterOptions writerOptions = new()
        {
            Indented = true,
            NewLine = "\n",
        };

        using (Utf8JsonWriter writer = new(output, writerOptions))
        {
            WriteCanonicalElement(writer, parsed.RootElement);
            writer.Flush();
        }

        return Encoding.UTF8.GetString(output.ToArray()) + "\n";
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject()
                    .OrderBy(static p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonicalElement(writer, property.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteCanonicalElement(writer, item);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}
