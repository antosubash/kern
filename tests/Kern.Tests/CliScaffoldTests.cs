using System.Text.Json;
using Kern.Cli;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class CliScaffoldTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] _expectedSsrFiles =
    [
        "MySsrApp.csproj",
        "Program.cs",
        "Bootstrap/AppOptions.cs",
        "Components/Pages/HomePage.razor",
        "wwwroot/css/kern.css",
        "AGENTS.md",
        "CLAUDE.md",
        "docs/kern/getting-started.md",
    ];

    private static readonly string[] _expectedInertiaFiles =
    [
        "MyInertiaApp.csproj",
        "Program.cs",
        "Bootstrap/AppOptions.cs",
        "Resources/views/app.html",
        "Resources/js/app.tsx",
        "Resources/js/pages/Home.tsx",
        "package.json",
        "vite.config.ts",
        "tsconfig.json",
        "biome.json",
        "AGENTS.md",
        "CLAUDE.md",
        "docs/kern/getting-started.md",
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

            string packageJson = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "package.json"),
                TestContext.Current.CancellationToken);
            using JsonDocument doc = JsonDocument.Parse(packageJson);
            JsonElement root = doc.RootElement;
            JsonElement deps = root.GetProperty("dependencies");
            JsonElement devDeps = root.GetProperty("devDependencies");

            Assert.Equal("myinertiaapp", root.GetProperty("name").GetString());
            Assert.Equal("^3.12.0", deps.GetProperty("@inertiajs/react").GetString());
            Assert.Equal("^19.3.1", deps.GetProperty("react").GetString());
            Assert.Equal("^19.3.1", deps.GetProperty("react-dom").GetString());
            Assert.Equal("^8.4.6", devDeps.GetProperty("vite").GetString());
            Assert.Equal("^7.1.2", devDeps.GetProperty("typescript").GetString());
            Assert.Equal("^2.6.12", devDeps.GetProperty("@biomejs/biome").GetString());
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
