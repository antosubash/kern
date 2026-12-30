using System.Net;
using System.Text.Json;

namespace Kern.Testing;

/// <summary>
/// Parsed Inertia page payload extracted from either a full HTML response (<c>data-page</c>)
/// or an <c>X-Inertia: true</c> JSON response.
/// </summary>
public sealed class InertiaTestResponse : IDisposable
{
    private static readonly JsonSerializerOptions _propJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly JsonDocument _document;

    internal InertiaTestResponse(JsonDocument document, string component, string url, string? version, JsonElement props)
    {
        _document = document;
        Component = component;
        Url = url;
        Version = version;
        Props = props;
    }

    public string Component { get; }

#pragma warning disable CA1056 // Matches Inertia page payload wire format where "url" is a relative path string.
    public string Url { get; }
#pragma warning restore CA1056

    public string? Version { get; }

    public JsonElement Props { get; }

    public bool HasProp(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return TryResolveProp(name, out _);
    }

    public T GetProp<T>(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (!TryResolveProp(name, out JsonElement element))
        {
            throw new KernAssertionException(
                $"Expected Inertia component '{Component}' to include prop '{name}', but it was missing.");
        }

        try
        {
            T? value = element.Deserialize<T>(_propJsonOptions);
            if (value is null && default(T) is not null)
            {
                throw new KernAssertionException(
                    $"Inertia prop '{name}' on component '{Component}' was null and cannot be converted to '{typeof(T).Name}'.");
            }

            return value!;
        }
        catch (JsonException ex)
        {
            throw new KernAssertionException(
                $"Inertia prop '{name}' on component '{Component}' could not be deserialized as '{typeof(T).Name}'.",
                ex);
        }
    }

    public void Dispose() => _document.Dispose();

    private bool TryResolveProp(string name, out JsonElement element)
    {
        if (Props.ValueKind == JsonValueKind.Object && Props.TryGetProperty(name, out element))
        {
            return true;
        }

        string[] segments = name.Split('.');
        if (segments.Length <= 1)
        {
            element = default;
            return false;
        }

        JsonElement current = Props;
        foreach (string segment in segments)
        {
            if (string.IsNullOrEmpty(segment)
                || current.ValueKind != JsonValueKind.Object
                || !current.TryGetProperty(segment, out current))
            {
                element = default;
                return false;
            }
        }

        element = current;
        return true;
    }
}

/// <summary>
/// Convenience helpers for issuing Inertia requests and asserting Inertia page responses.
/// </summary>
public static class InertiaTestExtensions
{
    private const string _inertiaHeader = "X-Inertia";
    private const string _partialComponentHeader = "X-Inertia-Partial-Component";
    private const string _partialDataHeader = "X-Inertia-Partial-Data";
    private const string _varyHeader = "Vary";
    private const string _dataPageMarker = "data-page=\"";

    public static async Task<HttpResponseMessage> GetInertiaAsync(
        this HttpClient client,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.TryAddWithoutValidation(_inertiaHeader, "true");
        return await client.SendAsync(request, cancellationToken);
    }

    public static async Task<HttpResponseMessage> GetInertiaPartialAsync(
        this HttpClient client,
        string path,
        string component,
        IReadOnlyList<string> onlyProps,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        ArgumentNullException.ThrowIfNull(onlyProps);

        if (onlyProps.Count == 0)
        {
            throw new ArgumentException("At least one prop name must be requested for a partial Inertia reload.", nameof(onlyProps));
        }

        for (int index = 0; index < onlyProps.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(onlyProps[index]))
            {
                throw new ArgumentException($"Prop name at index {index} must not be null or whitespace.", nameof(onlyProps));
            }
        }

        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.TryAddWithoutValidation(_inertiaHeader, "true");
        request.Headers.TryAddWithoutValidation(_partialComponentHeader, component.Trim());
        request.Headers.TryAddWithoutValidation(_partialDataHeader, string.Join(',', onlyProps.Select(static prop => prop.Trim())));
        return await client.SendAsync(request, cancellationToken);
    }

    public static async Task<InertiaTestResponse> AssertInertiaAsync(
        this HttpResponseMessage response,
        string? expectedComponent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (expectedComponent is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedComponent);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new KernAssertionException(
                $"Expected a successful Inertia response, but received HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }

        AssertVaryContainsInertia(response);

        string mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        string pageJson;
        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            AssertInertiaResponseHeader(response);
            pageJson = body;
        }
        else if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            pageJson = ExtractDataPageJson(body);
        }
        else
        {
            throw new KernAssertionException(
                $"Expected an Inertia response with content type 'application/json' or 'text/html', but received '{mediaType}'.");
        }

        JsonDocument document = ParsePageDocument(pageJson);
        try
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new KernAssertionException("Expected Inertia page payload to be a JSON object.");
            }

            if (!root.TryGetProperty("component", out JsonElement componentElement)
                || componentElement.ValueKind != JsonValueKind.String)
            {
                throw new KernAssertionException("Inertia page payload is missing a string 'component' field.");
            }

            if (!root.TryGetProperty("url", out JsonElement urlElement)
                || urlElement.ValueKind != JsonValueKind.String)
            {
                throw new KernAssertionException("Inertia page payload is missing a string 'url' field.");
            }

            if (!root.TryGetProperty("props", out JsonElement propsElement)
                || propsElement.ValueKind != JsonValueKind.Object)
            {
                throw new KernAssertionException("Inertia page payload is missing an object 'props' field.");
            }

            string component = componentElement.GetString()!;
            string url = urlElement.GetString()!;
            string? version = root.TryGetProperty("version", out JsonElement versionElement) && versionElement.ValueKind == JsonValueKind.String
                ? versionElement.GetString()
                : null;

            if (expectedComponent is not null && !string.Equals(component, expectedComponent, StringComparison.Ordinal))
            {
                throw new KernAssertionException(
                    $"Expected Inertia component '{expectedComponent}', but received '{component}'.");
            }

            return new InertiaTestResponse(document, component, url, version, propsElement);
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static void AssertVaryContainsInertia(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues(_varyHeader, out IEnumerable<string>? values))
        {
            foreach (string rawValue in values)
            {
                foreach (string token in rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (string.Equals(token, _inertiaHeader, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }
        }

        throw new KernAssertionException("Expected Inertia response to include 'Vary: X-Inertia'.");
    }

    private static void AssertInertiaResponseHeader(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues(_inertiaHeader, out IEnumerable<string>? values)
            || !values.Any(static value => string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase)))
        {
            throw new KernAssertionException("Expected JSON Inertia response to include header 'X-Inertia: true'.");
        }
    }

    private static string ExtractDataPageJson(string html)
    {
        int markerIndex = html.IndexOf(_dataPageMarker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            throw new KernAssertionException("Expected HTML Inertia response to contain a 'data-page' attribute.");
        }

        int valueStart = markerIndex + _dataPageMarker.Length;
        int relativeEnd = html.AsSpan(valueStart).IndexOf('"');
        if (relativeEnd < 0)
        {
            throw new KernAssertionException("HTML Inertia response contained an unterminated 'data-page' attribute.");
        }

        string encoded = html[valueStart..(valueStart + relativeEnd)];
        return WebUtility.HtmlDecode(encoded);
    }

    private static JsonDocument ParsePageDocument(string pageJson)
    {
        try
        {
            return JsonDocument.Parse(pageJson);
        }
        catch (JsonException ex)
        {
            throw new KernAssertionException("Inertia page payload could not be parsed as valid JSON.", ex);
        }
    }
}
