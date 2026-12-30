namespace Kern.Cli.Commands;

internal sealed record ProjectDiscoveryResult(
    string? ProjectPath,
    string? Error);

internal static class ProjectLocator
{
    public static ProjectDiscoveryResult FindProject(string directory, string? explicitProjectPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!string.IsNullOrWhiteSpace(explicitProjectPath))
        {
            string resolved = Path.GetFullPath(explicitProjectPath, directory);
            if (!File.Exists(resolved))
            {
                return new ProjectDiscoveryResult(null, $"Project file not found: '{explicitProjectPath}'.");
            }

            if (!resolved.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                return new ProjectDiscoveryResult(null, $"Expected a .csproj file, but received '{explicitProjectPath}'.");
            }

            return new ProjectDiscoveryResult(resolved, null);
        }

        if (!Directory.Exists(directory))
        {
            return new ProjectDiscoveryResult(null, $"Directory not found: '{directory}'.");
        }

        string[] projects = Directory.GetFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly)
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return projects.Length switch
        {
            0 => new ProjectDiscoveryResult(
                null,
                $"No .csproj file found in '{directory}'. Run this command inside a Kern project directory or pass --project."),
            1 => new ProjectDiscoveryResult(projects[0], null),
            _ => new ProjectDiscoveryResult(
                null,
                $"Multiple .csproj files found in '{directory}': {string.Join(", ", projects.Select(Path.GetFileName))}. Specify one with --project."),
        };
    }

    public static string DetectRenderingMode(string projectDirectory)
    {
        bool hasPackageJson = File.Exists(Path.Combine(projectDirectory, "package.json"));
        bool hasRazorPages = Directory.Exists(Path.Combine(projectDirectory, "Components")) &&
            Directory.EnumerateFiles(Path.Combine(projectDirectory, "Components"), "*.razor", SearchOption.AllDirectories).Any();
        bool hasInertiaPages = Directory.Exists(Path.Combine(projectDirectory, "Resources", "js", "pages")) ||
            HasInertiaDependency(projectDirectory);

        if (hasRazorPages && hasInertiaPages)
        {
            return "Hybrid (Blazor SSR + Inertia v3)";
        }

        if (hasInertiaPages || hasPackageJson)
        {
            return "Inertia v3";
        }

        if (hasRazorPages)
        {
            return "Blazor SSR";
        }

        return "Unknown";
    }

    public static string DescribeFrontend(string projectDirectory)
    {
        string packageJsonPath = Path.Combine(projectDirectory, "package.json");
        if (!File.Exists(packageJsonPath))
        {
            return "None (zero Node.js)";
        }

        bool hasViteConfig =
            File.Exists(Path.Combine(projectDirectory, "vite.config.ts")) ||
            File.Exists(Path.Combine(projectDirectory, "vite.config.js")) ||
            File.Exists(Path.Combine(projectDirectory, "vite.config.mts"));

        return hasViteConfig ? "package.json + Vite" : "package.json";
    }

    private static bool HasInertiaDependency(string projectDirectory)
    {
        string packageJsonPath = Path.Combine(projectDirectory, "package.json");
        if (!File.Exists(packageJsonPath))
        {
            return false;
        }

        string contents = File.ReadAllText(packageJsonPath);
        return contents.Contains("@inertiajs/", StringComparison.OrdinalIgnoreCase);
    }
}
