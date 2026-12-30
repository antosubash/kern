using System.Security.Cryptography;
using System.Text;
using Kern.Inertia;

namespace Kern.Tests;

public sealed class ViteManifestTests : IDisposable
{
    private readonly string _webRoot;

    public ViteManifestTests()
    {
        _webRoot = Path.Combine(Path.GetTempPath(), $"kern-vite-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_webRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_webRoot))
        {
            Directory.Delete(_webRoot, recursive: true);
        }
    }

    [Fact]
    public void DevMode_WithReactRefresh_EmitsPreambleClientAndEntryScript()
    {
        WriteHotFile("http://localhost:5173/");
        KernVite vite = new(new KernViteOptions { UseReactRefresh = true }, _webRoot);

        Assert.True(vite.IsRunningHot());
        string tags = vite.RenderTags();

        Assert.Contains("/@react-refresh", tags, StringComparison.Ordinal);
        Assert.Contains("window.__vite_plugin_react_preamble_installed__ = true", tags, StringComparison.Ordinal);
        Assert.Contains("<script type=\"module\" src=\"http://localhost:5173/@vite/client\"></script>", tags, StringComparison.Ordinal);
        Assert.Contains("<script type=\"module\" src=\"http://localhost:5173/Resources/js/app.tsx\"></script>", tags, StringComparison.Ordinal);
        Assert.Equal(string.Empty, vite.GetManifestHash());
    }

    [Fact]
    public void DevMode_WithoutReactRefresh_OmitsPreamble()
    {
        WriteHotFile("http://localhost:5173");
        KernVite vite = new(new KernViteOptions { UseReactRefresh = false }, _webRoot);

        string tags = vite.RenderTags();

        Assert.DoesNotContain("@react-refresh", tags, StringComparison.Ordinal);
        Assert.Contains("<script type=\"module\" src=\"http://localhost:5173/@vite/client\"></script>", tags, StringComparison.Ordinal);
        Assert.Contains("<script type=\"module\" src=\"http://localhost:5173/Resources/js/app.tsx\"></script>", tags, StringComparison.Ordinal);
    }

    [Fact]
    public void ProdMode_EmitsDeduplicatedCycleSafeStylesheetsScriptAndDeterministicHash()
    {
        const string manifestJson =
            """
            {
              "Resources/js/app.tsx": {
                "file": "assets/app-123.js",
                "css": ["assets/app-123.css", "assets/shared-456.css"],
                "imports": ["_chunk-a.js"]
              },
              "_chunk-a.js": {
                "file": "assets/chunk-a.js",
                "css": ["assets/shared-456.css", "assets/chunk-a.css"],
                "imports": ["_chunk-b.js"]
              },
              "_chunk-b.js": {
                "file": "assets/chunk-b.js",
                "css": ["assets/chunk-b.css"],
                "imports": ["_chunk-a.js"]
              }
            }
            """;

        WriteManifest(manifestJson);
        KernVite vite = new(new KernViteOptions(), _webRoot);

        Assert.False(vite.IsRunningHot());
        Assert.True(vite.HasManifest());

        string tags = vite.RenderTags();
        Assert.Equal(1, CountOccurrences(tags, "assets/shared-456.css"));
        Assert.Contains("<link rel=\"stylesheet\" href=\"/build/assets/chunk-b.css\" />", tags, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"stylesheet\" href=\"/build/assets/chunk-a.css\" />", tags, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"stylesheet\" href=\"/build/assets/app-123.css\" />", tags, StringComparison.Ordinal);
        Assert.Contains("<script type=\"module\" src=\"/build/assets/app-123.js\"></script>", tags, StringComparison.Ordinal);

        string expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifestJson)));
        string actualHash = vite.GetManifestHash();
        Assert.Equal(64, actualHash.Length);
        Assert.Equal(expectedHash, actualHash);
    }

    [Fact]
    public void MissingEntryPoint_ThrowsInvalidOperationException()
    {
        WriteManifest("""{"Resources/js/other.tsx":{"file":"assets/other.js"}}""");
        KernVite vite = new(new KernViteOptions(), _webRoot);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => vite.RenderTags());
        Assert.Contains("Resources/js/app.tsx", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedManifestJson_ThrowsInvalidOperationException()
    {
        WriteManifest("{ not valid json");
        KernVite vite = new(new KernViteOptions(), _webRoot);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => vite.RenderTags());
        Assert.Contains("malformed JSON", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingHotFileAndManifest_ThrowsInvalidOperationException()
    {
        KernVite vite = new(new KernViteOptions(), _webRoot);

        Assert.False(vite.IsRunningHot());
        Assert.False(vite.HasManifest());
        Assert.Equal(string.Empty, vite.GetManifestHash());
        Assert.Throws<InvalidOperationException>(() => vite.RenderTags());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://localhost:5173")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not-a-url")]
    public void InvalidHotFileUrl_ThrowsInvalidOperationException(string content)
    {
        WriteHotFile(content);
        KernVite vite = new(new KernViteOptions(), _webRoot);

        Assert.Throws<InvalidOperationException>(() => vite.RenderTags());
    }

    private void WriteHotFile(string content)
    {
        string path = Path.Combine(_webRoot, "hot");
        File.WriteAllText(path, content);
    }

    private void WriteManifest(string content)
    {
        string manifestDir = Path.Combine(_webRoot, "build", ".vite");
        Directory.CreateDirectory(manifestDir);
        File.WriteAllText(
            Path.Combine(manifestDir, "manifest.json"),
            content,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
