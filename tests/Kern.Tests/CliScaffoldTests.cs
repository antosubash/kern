using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Kern.Cli;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed partial class CliScaffoldTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] _expectedSsrFiles =
    [
        "MySsrApp.slnx",
        "MySsrApp.csproj",
        "Properties/launchSettings.json",
        "Program.cs",
        "Bootstrap/AppOptions.cs",
        "Routes/ApiRoutes.cs",
        "Components/Pages/HomePage.razor",
        "wwwroot/css/kern.css",
        "AGENTS.md",
        "CLAUDE.md",
        "docs/kern/getting-started.md",
        "docs/kern/cli.md",
        "docs/kern/packages.md",
        "docs/kern/auth.md",
        "docs/kern/ai.md",
        "docs/kern/observability.md",
        "docs/kern/cache.md",
        "docs/kern/rate-limiting.md",
        "docs/kern/verification.md",
    ];

    private static readonly string[] _expectedInertiaFiles =
    [
        "MyInertiaApp.slnx",
        "MyInertiaApp.csproj",
        "Properties/launchSettings.json",
        "Program.cs",
        "Bootstrap/AppOptions.cs",
        "Routes/ApiRoutes.cs",
        "Models/HomeProps.cs",
        "Resources/views/app.html",
        "Resources/js/app.tsx",
        "Resources/js/lib/useKernLive.ts",
        "Resources/js/vite-env.d.ts",
        "Resources/js/pages/Home.tsx",
        "package.json",
        "vite.config.ts",
        "tsconfig.json",
        "biome.json",
        "AGENTS.md",
        "CLAUDE.md",
        "docs/kern/getting-started.md",
        "docs/kern/cli.md",
        "docs/kern/packages.md",
        "docs/kern/auth.md",
        "docs/kern/ai.md",
        "docs/kern/observability.md",
        "docs/kern/cache.md",
        "docs/kern/rate-limiting.md",
        "docs/kern/verification.md",
    ];

    [Fact]
    public async Task NewSsrTemplate_CreatesExpectedFilesWithoutPackageJson()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            using TestConsole console = CreateConsole();
            FakeTimeProvider timeProvider = new(_fixedNow);

            int exitCode = await KernCliApp.RunAsync(
                ["new", "MySsrApp", "--template", "ssr", "-o", tempDir],
                console,
                timeProvider,
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            foreach (string relativePath in _expectedSsrFiles)
            {
                Assert.True(
                    File.Exists(Path.Combine(tempDir, relativePath)),
                    $"Expected SSR template file '{relativePath}' to exist.");
            }

            Assert.False(File.Exists(Path.Combine(tempDir, "package.json")));

            await AssertCommonScaffoldContractsAsync(
                tempDir,
                "MySsrApp",
                ["Kern.Core", "Kern.Verify"],
                TestContext.Current.CancellationToken);

            string ssrAppOptions = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "Bootstrap/AppOptions.cs"),
                TestContext.Current.CancellationToken);
            Assert.Contains("KernVerifyPackage", ssrAppOptions, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task NewInertiaTemplate_CreatesExpectedFilesAndLatestPackageVersions()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            using TestConsole console = CreateConsole();
            FakeTimeProvider timeProvider = new(_fixedNow);

            int exitCode = await KernCliApp.RunAsync(
                ["new", "MyInertiaApp", "--template", "inertia", "-o", tempDir],
                console,
                timeProvider,
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            foreach (string relativePath in _expectedInertiaFiles)
            {
                Assert.True(
                    File.Exists(Path.Combine(tempDir, relativePath)),
                    $"Expected Inertia template file '{relativePath}' to exist.");
            }

            await AssertCommonScaffoldContractsAsync(
                tempDir,
                "MyInertiaApp",
                ["Kern.Core", "Kern.Inertia", "Kern.Verify", "Kern.Generators"],
                TestContext.Current.CancellationToken);

            string inertiaCsproj = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "MyInertiaApp.csproj"),
                TestContext.Current.CancellationToken);
            XDocument inertiaCsprojDoc = XDocument.Parse(inertiaCsproj);
            XElement generatorsRef = Assert.Single(
                inertiaCsprojDoc.Descendants("PackageReference"),
                static e => string.Equals(e.Attribute("Include")?.Value, "Kern.Generators", StringComparison.Ordinal));
            Assert.Equal("all", generatorsRef.Attribute("PrivateAssets")?.Value);
            Assert.Null(generatorsRef.Attribute("OutputItemType"));
            Assert.Null(generatorsRef.Attribute("ReferenceOutputAssembly"));

            string appOptions = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "Bootstrap/AppOptions.cs"),
                TestContext.Current.CancellationToken);
            Assert.Contains("KernInertiaPackage", appOptions, StringComparison.Ordinal);
            Assert.Contains("KernVerifyPackage", appOptions, StringComparison.Ordinal);

            string appHtml = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "Resources/views/app.html"),
                TestContext.Current.CancellationToken);
            Assert.Contains("{{title}}", appHtml, StringComparison.Ordinal);
            Assert.Contains("{{head}}", appHtml, StringComparison.Ordinal);
            Assert.Contains("{{body}}", appHtml, StringComparison.Ordinal);

            string packageJson = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "package.json"),
                TestContext.Current.CancellationToken);
            using JsonDocument doc = JsonDocument.Parse(packageJson);
            JsonElement root = doc.RootElement;
            JsonElement deps = root.GetProperty("dependencies");
            JsonElement devDeps = root.GetProperty("devDependencies");

            Assert.Equal("myinertiaapp", root.GetProperty("name").GetString());
            Assert.Equal("^3.12.0", deps.GetProperty("@inertiajs/react").GetString());
            Assert.Equal("^11.0.0", deps.GetProperty("@microsoft/signalr").GetString());
            Assert.Equal("^19.3.1", deps.GetProperty("react").GetString());
            Assert.Equal("^19.3.1", deps.GetProperty("react-dom").GetString());
            Assert.Equal("^8.4.6", devDeps.GetProperty("vite").GetString());
            Assert.Equal("^7.1.2", devDeps.GetProperty("typescript").GetString());
            Assert.Equal("^2.6.12", devDeps.GetProperty("@biomejs/biome").GetString());

            string biomeJson = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "biome.json"),
                TestContext.Current.CancellationToken);
            using JsonDocument biomeDoc = JsonDocument.Parse(biomeJson);
            JsonElement rules = biomeDoc.RootElement.GetProperty("linter").GetProperty("rules");
            Assert.Equal("recommended", rules.GetProperty("preset").GetString());
            Assert.DoesNotContain("\"noVar\"", biomeJson, StringComparison.Ordinal);

            string viteEnv = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "Resources/js/vite-env.d.ts"),
                TestContext.Current.CancellationToken);
            Assert.Contains("vite/client", viteEnv, StringComparison.Ordinal);

            string useKernLive = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "Resources/js/lib/useKernLive.ts"),
                TestContext.Current.CancellationToken);
            Assert.Contains("export function useKernLive", useKernLive, StringComparison.Ordinal);
            Assert.Contains("@microsoft/signalr", useKernLive, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task NewWithForce_SucceedsOnNonEmptyDirectory()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            string markerPath = Path.Combine(tempDir, "existing.txt");
            await File.WriteAllTextAsync(markerPath, "present", TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            FakeTimeProvider timeProvider = new(_fixedNow);

            int exitCode = await KernCliApp.RunAsync(
                ["new", "MySsrApp", "--template", "ssr", "-o", tempDir, "--force"],
                console,
                timeProvider,
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(markerPath));
            Assert.True(File.Exists(Path.Combine(tempDir, "MySsrApp.csproj")));
            Assert.True(File.Exists(Path.Combine(tempDir, "Bootstrap/AppOptions.cs")));
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    private static async Task AssertCommonScaffoldContractsAsync(
        string projectDir,
        string appName,
        string[] expectedPackages,
        CancellationToken cancellationToken)
    {
        string slnx = await File.ReadAllTextAsync(
            Path.Combine(projectDir, $"{appName}.slnx"),
            cancellationToken);
        XDocument slnxDoc = XDocument.Parse(slnx);
        Assert.Contains(
            slnxDoc.Descendants("Project"),
            element => element.Attribute("Path")?.Value.Contains($"{appName}.csproj", StringComparison.Ordinal) == true);

        string programCs = await File.ReadAllTextAsync(
            Path.Combine(projectDir, "Program.cs"),
            cancellationToken);
        Assert.Contains("KernApp.RunAsync(args, AppOptions.Create())", programCs, StringComparison.Ordinal);

        string csproj = await File.ReadAllTextAsync(
            Path.Combine(projectDir, $"{appName}.csproj"),
            cancellationToken);
        XDocument csprojDoc = XDocument.Parse(csproj);
        foreach (string packageId in expectedPackages)
        {
            XElement? packageRef = csprojDoc
                .Descendants("PackageReference")
                .FirstOrDefault(element => string.Equals(element.Attribute("Include")?.Value, packageId, StringComparison.Ordinal));

            Assert.NotNull(packageRef);
            string? version = packageRef.Attribute("Version")?.Value;
            Assert.NotNull(version);
            Assert.False(string.IsNullOrWhiteSpace(version), $"Expected Version attribute on PackageReference '{packageId}'.");
            Assert.DoesNotContain("+", version, StringComparison.Ordinal);
            Assert.Matches(CleanSemVerRegex(), version);
        }

        string launchSettings = await File.ReadAllTextAsync(
            Path.Combine(projectDir, "Properties/launchSettings.json"),
            cancellationToken);
        using JsonDocument launchDoc = JsonDocument.Parse(launchSettings);
        JsonElement httpProfile = launchDoc.RootElement.GetProperty("profiles").GetProperty("http");
        Assert.Equal("Development", httpProfile.GetProperty("environmentVariables").GetProperty("ASPNETCORE_ENVIRONMENT").GetString());
    }

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*)?$")]
    private static partial Regex CleanSemVerRegex();

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"kern-cli-scaffold-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(120);
        return console;
    }
}
