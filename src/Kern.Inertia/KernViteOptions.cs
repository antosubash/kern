namespace Kern.Inertia;

public sealed class KernViteOptions
{
    public string BuildDirectory { get; set; } = "build";

    public string ManifestPath { get; set; } = ".vite/manifest.json";

    public string HotFilePath { get; set; } = "hot";

    public string EntryPoint { get; set; } = "Resources/js/app.tsx";

    public bool UseReactRefresh { get; set; } = true;

    public string? BasePath { get; set; }

    internal string GetEffectiveBasePath()
    {
        string raw = !string.IsNullOrWhiteSpace(BasePath)
            ? BasePath
            : $"/{BuildDirectory.Trim('/')}";

        string trimmed = raw.Trim('/');
        return trimmed.Length == 0 ? "/" : $"/{trimmed}/";
    }
}
