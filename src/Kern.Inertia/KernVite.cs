using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;

namespace Kern.Inertia;

public sealed class KernVite
{
    private static readonly JsonSerializerOptions _manifestJsonOptions = CreateManifestJsonOptions();

    private readonly KernViteOptions _options;
    private readonly string _webRootPath;
    private readonly Lock _cacheLock = new();

    private Dictionary<string, ViteManifestEntry>? _cachedManifest;
    private DateTime _cachedManifestWriteTimeUtc;
    private long _cachedManifestLength;

    private string? _cachedHash;
    private DateTime _cachedHashWriteTimeUtc;
    private long _cachedHashLength;

    public KernVite(KernViteOptions options, IWebHostEnvironment environment)
        : this(options, ResolveWebRootPath(environment))
    {
    }

    public KernVite(KernViteOptions options, string webRootPath)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(webRootPath);

        _options = options;
        _webRootPath = webRootPath;
    }

    public bool IsRunningHot() => File.Exists(GetHotFileFullPath());

    public bool HasManifest() => File.Exists(GetManifestFullPath());

    public string RenderTags(params string[] entryPoints) =>
        RenderTagsWithNonce(cspNonce: null, entryPoints);

    public string RenderTagsWithNonce(string? cspNonce, params string[] entryPoints)
    {
        string[] entries = entryPoints is { Length: > 0 }
            ? entryPoints
            : [_options.EntryPoint];

        for (int i = 0; i < entries.Length; i++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entries[i], nameof(entryPoints));
        }

        string nonceAttr = string.IsNullOrWhiteSpace(cspNonce)
            ? string.Empty
            : $" nonce=\"{HtmlEncoder.Default.Encode(cspNonce)}\"";

        string hotPath = GetHotFileFullPath();
        if (File.Exists(hotPath))
        {
            return RenderHotTags(hotPath, entries, nonceAttr);
        }

        string manifestPath = GetManifestFullPath();
        if (File.Exists(manifestPath))
        {
            return RenderManifestTags(manifestPath, entries, nonceAttr);
        }

        throw new InvalidOperationException(
            $"Neither the Vite hot file ('{hotPath}') nor the Vite manifest ('{manifestPath}') was found. " +
            "Start the Vite dev server or build frontend assets before rendering.");
    }

    public string GetManifestHash()
    {
        if (IsRunningHot())
        {
            return string.Empty;
        }

        string manifestPath = GetManifestFullPath();
        FileInfo info = new(manifestPath);
        if (!info.Exists)
        {
            return string.Empty;
        }

        DateTime writeTimeUtc = info.LastWriteTimeUtc;
        long length = info.Length;

        lock (_cacheLock)
        {
            if (_cachedHash is not null &&
                _cachedHashWriteTimeUtc == writeTimeUtc &&
                _cachedHashLength == length)
            {
                return _cachedHash;
            }

            byte[] bytes = File.ReadAllBytes(manifestPath);
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            _cachedHash = hash;
            _cachedHashWriteTimeUtc = writeTimeUtc;
            _cachedHashLength = length;
            return hash;
        }
    }

    private string RenderHotTags(string hotPath, string[] entries, string nonceAttr)
    {
        string rawUrl = File.ReadAllText(hotPath).Trim();
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            throw new InvalidOperationException($"Vite hot file '{hotPath}' is empty.");
        }

        string devUrl = rawUrl.TrimEnd('/');
        if (!Uri.TryCreate(devUrl, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                $"Vite hot file '{hotPath}' must contain a valid http:// or https:// URL, but contained '{rawUrl}'.");
        }

        StringBuilder builder = new();

        if (_options.UseReactRefresh)
        {
            string jsUrl = JavaScriptEncoder.Default.Encode($"{devUrl}/@react-refresh");
            builder.Append("<script type=\"module\"").Append(nonceAttr).Append(">\n");
            builder.Append("import RefreshRuntime from '").Append(jsUrl).Append("'\n");
            builder.Append("RefreshRuntime.injectIntoGlobalHook(window)\n");
            builder.Append("window.$RefreshReg$ = () => {}\n");
            builder.Append("window.$RefreshSig$ = () => (type) => type\n");
            builder.Append("window.__vite_plugin_react_preamble_installed__ = true\n");
            builder.Append("</script>\n");
        }

        string encodedDevUrl = HtmlEncoder.Default.Encode(devUrl);
        builder.Append("<script type=\"module\"")
            .Append(nonceAttr)
            .Append(" src=\"")
            .Append(encodedDevUrl)
            .Append("/@vite/client\"></script>");

        foreach (string entry in entries)
        {
            string normalizedEntry = entry.TrimStart('/');
            string encodedEntry = HtmlEncoder.Default.Encode(normalizedEntry);
            builder.Append("\n<script type=\"module\"")
                .Append(nonceAttr)
                .Append(" src=\"")
                .Append(encodedDevUrl)
                .Append('/')
                .Append(encodedEntry)
                .Append("\"></script>");
        }

        return builder.ToString();
    }

    private string RenderManifestTags(string manifestPath, string[] entries, string nonceAttr)
    {
        Dictionary<string, ViteManifestEntry> manifest = LoadManifest(manifestPath);
        string basePath = _options.GetEffectiveBasePath();

        List<string> cssFiles = [];
        HashSet<string> seenCss = new(StringComparer.Ordinal);
        HashSet<string> visitedChunks = new(StringComparer.Ordinal);
        List<string> scriptFiles = [];
        HashSet<string> seenScripts = new(StringComparer.Ordinal);

        foreach (string entry in entries)
        {
            if (!manifest.TryGetValue(entry, out ViteManifestEntry? chunk))
            {
                throw new InvalidOperationException(
                    $"Vite manifest entry '{entry}' was not found in '{manifestPath}'.");
            }

            CollectStylesheets(entry, chunk, manifest, visitedChunks, seenCss, cssFiles);

            if (string.IsNullOrWhiteSpace(chunk.File))
            {
                throw new InvalidOperationException(
                    $"Vite manifest entry '{entry}' in '{manifestPath}' is missing a valid 'file' property.");
            }

            if (chunk.File.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
            {
                if (seenCss.Add(chunk.File))
                {
                    cssFiles.Add(chunk.File);
                }
            }
            else if (seenScripts.Add(chunk.File))
            {
                scriptFiles.Add(chunk.File);
            }
        }

        StringBuilder builder = new();

        foreach (string cssFile in cssFiles)
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            string href = HtmlEncoder.Default.Encode($"{basePath}{cssFile.TrimStart('/')}");
            builder.Append("<link rel=\"stylesheet\"").Append(nonceAttr).Append(" href=\"").Append(href).Append("\" />");
        }

        foreach (string scriptFile in scriptFiles)
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            string src = HtmlEncoder.Default.Encode($"{basePath}{scriptFile.TrimStart('/')}");
            builder.Append("<script type=\"module\"").Append(nonceAttr).Append(" src=\"").Append(src).Append("\"></script>");
        }

        return builder.ToString();
    }

    private static void CollectStylesheets(
        string key,
        ViteManifestEntry chunk,
        Dictionary<string, ViteManifestEntry> manifest,
        HashSet<string> visitedChunks,
        HashSet<string> seenCss,
        List<string> cssFiles)
    {
        if (!visitedChunks.Add(key))
        {
            return;
        }

        if (chunk.Imports is not null)
        {
            foreach (string importKey in chunk.Imports)
            {
                if (manifest.TryGetValue(importKey, out ViteManifestEntry? importedChunk))
                {
                    CollectStylesheets(importKey, importedChunk, manifest, visitedChunks, seenCss, cssFiles);
                }
            }
        }

        if (chunk.Css is not null)
        {
            foreach (string cssFile in chunk.Css)
            {
                if (!string.IsNullOrWhiteSpace(cssFile) && seenCss.Add(cssFile))
                {
                    cssFiles.Add(cssFile);
                }
            }
        }
    }

    private Dictionary<string, ViteManifestEntry> LoadManifest(string manifestPath)
    {
        FileInfo info = new(manifestPath);
        DateTime writeTimeUtc = info.LastWriteTimeUtc;
        long length = info.Length;

        lock (_cacheLock)
        {
            if (_cachedManifest is not null &&
                _cachedManifestWriteTimeUtc == writeTimeUtc &&
                _cachedManifestLength == length)
            {
                return _cachedManifest;
            }

            string json = File.ReadAllText(manifestPath);
            Dictionary<string, ViteManifestEntry>? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<Dictionary<string, ViteManifestEntry>>(json, _manifestJsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"Vite manifest '{manifestPath}' contains malformed JSON.",
                    ex);
            }

            if (parsed is null)
            {
                throw new InvalidOperationException(
                    $"Vite manifest '{manifestPath}' did not contain a JSON object.");
            }

            Dictionary<string, ViteManifestEntry> ordinal = new(parsed, StringComparer.Ordinal);
            _cachedManifest = ordinal;
            _cachedManifestWriteTimeUtc = writeTimeUtc;
            _cachedManifestLength = length;
            return ordinal;
        }
    }

    private string GetHotFileFullPath() =>
        Path.Combine(_webRootPath, _options.HotFilePath);

    private string GetManifestFullPath() =>
        Path.Combine(_webRootPath, _options.BuildDirectory, _options.ManifestPath);

    private static string ResolveWebRootPath(IWebHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return !string.IsNullOrEmpty(environment.WebRootPath)
            ? environment.WebRootPath
            : Path.Combine(environment.ContentRootPath, "wwwroot");
    }

    private static JsonSerializerOptions CreateManifestJsonOptions()
    {
        JsonSerializerOptions options = new()
        {
            PropertyNameCaseInsensitive = true,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private sealed class ViteManifestEntry
    {
        [JsonPropertyName("file")]
        public string? File { get; init; }

        [JsonPropertyName("css")]
        public string[]? Css { get; init; }

        [JsonPropertyName("imports")]
        public string[]? Imports { get; init; }
    }
}
