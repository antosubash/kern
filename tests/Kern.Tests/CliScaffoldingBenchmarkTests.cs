using Kern.Cli;
using Kern.Cli.Commands;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class CliScaffoldingBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public CliScaffoldingBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task ScaffoldingAndWatcherHotPaths_StayFastUnderRepeatedExecution()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string rootDir = Path.Combine(Path.GetTempPath(), $"kern-cli-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDir);

        try
        {
            // 1. Benchmark `kern new --template ssr --preset full`
            HotPathBenchmarkMetrics.BenchmarkResult newFullSsr = await HotPathBenchmarkMetrics.MeasureAsync(
                "kern new --template ssr --preset full",
                warmup: 3,
                iterations: 25,
                async i =>
                {
                    string outDir = Path.Combine(rootDir, $"ssr-{i}");
                    TestConsole console = new();
                    int exit = await KernCliApp.RunAsync(
                        ["new", $"BenchApp{i}", "--template", "ssr", "--preset", "full", "--output", outDir],
                        console,
                        new FakeTimeProvider(),
                        ct);
                    Assert.Equal(0, exit);
                });

            // 2. Benchmark `make:factory`, `make:policy`, `make:notification`, `make:job-middleware`
            string makeDir = Path.Combine(rootDir, "make-target");
            Directory.CreateDirectory(makeDir);
            await File.WriteAllTextAsync(
                Path.Combine(makeDir, "BenchMake.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><RootNamespace>BenchMake</RootNamespace></PropertyGroup></Project>",
                ct);

            string[] makeKinds = ["make:factory", "make:policy", "make:notification", "make:job-middleware"];
            HotPathBenchmarkMetrics.BenchmarkResult makeExtended = await HotPathBenchmarkMetrics.MeasureAsync(
                "kern make:{factory,policy,notification,job-middleware} (--force)",
                warmup: 4,
                iterations: 40,
                async i =>
                {
                    string kind = makeKinds[i % makeKinds.Length];
                    TestConsole console = new();
                    int exit = await KernCliApp.RunAsync(
                        [kind, "Order", "--output", makeDir, "--force"],
                        console,
                        new FakeTimeProvider(),
                        ct);
                    Assert.Equal(0, exit);
                });

            // 3. Benchmark DevCommand.ShouldTriggerTypeRegeneration (file-watcher hot path)
            string[] samplePaths =
            [
                "Models/TaskProps.cs",
                "Routes\\AppRoutes.cs",
                "bin/Debug/net11.0/Foo.cs",
                "obj/Release/net11.0/Generated.cs",
                "node_modules/pkg/index.cs",
                "wwwroot/build/app.cs",
                "Resources/js/pages/Home.tsx",
                "Handlers/TaskHandlers.cs",
            ];

            HotPathBenchmarkMetrics.BenchmarkResult watcherFilter = await HotPathBenchmarkMetrics.MeasureAsync(
                "DevCommand.ShouldTriggerTypeRegeneration (x100 paths)",
                warmup: 20,
                iterations: 200,
                _ =>
                {
                    int triggered = 0;
                    for (int n = 0; n < 100; n++)
                    {
                        if (DevCommand.ShouldTriggerTypeRegeneration(samplePaths[n % samplePaths.Length]))
                        {
                            triggered++;
                        }
                    }

                    Assert.True(triggered > 0);
                    return ValueTask.CompletedTask;
                });

            _output.WriteLine(newFullSsr.Format());
            _output.WriteLine(makeExtended.Format());
            _output.WriteLine(watcherFilter.Format());

            Assert.True(newFullSsr.P95Ms < 250.0, $"Expected kern new --preset full p95 < 250 ms, actual {newFullSsr.P95Ms:F2} ms.");
            Assert.True(makeExtended.P95Ms < 100.0, $"Expected make:* p95 < 100 ms, actual {makeExtended.P95Ms:F2} ms.");
            Assert.True(watcherFilter.P95Ms < 5.0, $"Expected watcher filter (100 paths) p95 < 5 ms, actual {watcherFilter.P95Ms:F2} ms.");
        }
        finally
        {
            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task NewCommand_InertiaFullPreset_WiresInertiaAndAllBatteries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-inertia-full-{Guid.NewGuid():N}");

        try
        {
            TestConsole console = new();
            int exit = await KernCliApp.RunAsync(
                ["new", "InertiaFullApp", "--template", "inertia", "--preset", "full", "--output", tempDir],
                console,
                new FakeTimeProvider(),
                ct);

            Assert.Equal(0, exit);

            string csproj = await File.ReadAllTextAsync(Path.Combine(tempDir, "InertiaFullApp.csproj"), ct);
            string appOptions = await File.ReadAllTextAsync(Path.Combine(tempDir, "Bootstrap", "AppOptions.cs"), ct);

            Assert.Contains("Include=\"Kern.Inertia\"", csproj, StringComparison.Ordinal);
            Assert.Contains("Include=\"Kern.Redis\"", csproj, StringComparison.Ordinal);
            Assert.Contains("Include=\"Kern.Storage\"", csproj, StringComparison.Ordinal);
            Assert.Contains("Include=\"Kern.Mail\"", csproj, StringComparison.Ordinal);
            Assert.Contains("Include=\"Kern.Admin\"", csproj, StringComparison.Ordinal);
            Assert.Contains("new KernAdminPackage(", appOptions, StringComparison.Ordinal);
            Assert.Contains("AddPolicy(\"KernAdmin\"", appOptions, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("make:factory", "123Invalid")]
    [InlineData("make:policy", "../Escape")]
    [InlineData("make:notification", "Bad Name")]
    [InlineData("make:job-middleware", "")]
    public async Task MakeExtendedCommands_InvalidNames_FailLoudly(string command, string badName)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-make-bad-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "DemoApp.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><RootNamespace>DemoApp</RootNamespace></PropertyGroup></Project>",
                ct);

            TestConsole console = new();
            int exit = await KernCliApp.RunAsync(
                [command, badName, "--output", tempDir],
                console,
                new FakeTimeProvider(),
                ct);

            Assert.Equal(1, exit);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
