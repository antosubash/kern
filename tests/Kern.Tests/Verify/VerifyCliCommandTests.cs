using System.Text.Json;
using Kern.Cli;
using Kern.Cli.Commands;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests.Verify;

public sealed class VerifyCliCommandTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _csprojPath;

    public VerifyCliCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kern-cli-verify-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _csprojPath = Path.Combine(_tempDir, "SampleApp.csproj");
        File.WriteAllText(_csprojPath, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KernVerifyCombinesStaticChecksAndAppVerifyIntoUnifiedJsonReport()
    {
        List<(string FileName, IReadOnlyList<string> Args)> invocations = [];
        FakeProcessRunner runner = new((fileName, args, _) =>
        {
            invocations.Add((fileName, args));
            if (args.Contains("verify"))
            {
                return new ProcessCommandResult(0, """{"schemaVersion":1,"passed":true,"summary":{"total":3,"passed":3,"failed":0,"skipped":0}}""", string.Empty);
            }

            return new ProcessCommandResult(0, "ok", string.Empty);
        });

        TestConsole console = new();
        FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 30, 14, 0, 0, TimeSpan.Zero));

        int exitCode = await KernCliApp.RunAsync(
            ["verify", "--project", _csprojPath, "--feature", "auth", "--no-browser", "--json"],
            console,
            time,
            runner,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal(3, invocations.Count); // dotnet build, dotnet format, dotnet run -- verify

        using JsonDocument doc = JsonDocument.Parse(console.Output);
        JsonElement root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("passed").GetBoolean());
        Assert.Equal("SampleApp.csproj", root.GetProperty("project").GetString());
        Assert.Equal(2, root.GetProperty("staticChecks").GetArrayLength());
        Assert.True(root.GetProperty("appReport").GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task KernVerifyRefusesConflictingStaticOnlyAndAppOnlyFlagsWithExitCode2()
    {
        TestConsole console = new();
        int exitCode = await KernCliApp.RunAsync(
            ["verify", "--project", _csprojPath, "--static-only", "--app-only"],
            console,
            TimeProvider.System,
            new FakeProcessRunner(static (_, _, _) => new ProcessCommandResult(0, string.Empty, string.Empty)),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, exitCode);
        Assert.Contains("Cannot combine --static-only and --app-only", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KernVerifyPropagatesFailureExitCodeWhenStaticBuildFails()
    {
        FakeProcessRunner runner = new(static (_, args, _) =>
            args.Contains("build")
                ? new ProcessCommandResult(1, string.Empty, "error CS1002: ; expected")
                : new ProcessCommandResult(0, string.Empty, string.Empty));

        TestConsole console = new();
        int exitCode = await KernCliApp.RunAsync(
            ["verify", "--project", _csprojPath, "--static-only", "--json"],
            console,
            TimeProvider.System,
            runner,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        using JsonDocument doc = JsonDocument.Parse(console.Output);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task KernVerifyAutoInstallsAndWiresKernVerifyWhenMissingThenRunsVerify()
    {
        await File.WriteAllTextAsync(
            _csprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <ItemGroup>
                <PackageReference Include="Kern.Core" Version="0.0.1" />
              </ItemGroup>
            </Project>
            """,
            TestContext.Current.CancellationToken);

        string bootstrapDir = Path.Combine(_tempDir, "Bootstrap");
        Directory.CreateDirectory(bootstrapDir);
        string appOptionsPath = Path.Combine(bootstrapDir, "AppOptions.cs");
        await File.WriteAllTextAsync(
            appOptionsPath,
            """
            using Kern.Core;
            using SampleApp.Routes;

            namespace SampleApp.Bootstrap;

            public static class AppOptions
            {
                public static KernOptions Create() =>
                    new()
                    {
                        AppName = "SampleApp",
                        Routes =
                        {
                            Web = WebRoutes.Map,
                        },
                    };
            }
            """,
            TestContext.Current.CancellationToken);

        int verifyCalls = 0;
        List<IReadOnlyList<string>> recordedArgs = [];
        FakeProcessRunner runner = new((_, args, _) =>
        {
            recordedArgs.Add(args);
            if (args.Contains("verify"))
            {
                verifyCalls++;
                return verifyCalls == 1
                    ? new ProcessCommandResult(1, "Command 'verify' is not defined.\nRun list to see available commands.", string.Empty)
                    : new ProcessCommandResult(0, """{"schemaVersion":1,"passed":true,"summary":{"total":2,"passed":2,"failed":0,"skipped":0}}""", string.Empty);
            }

            return new ProcessCommandResult(0, "ok", string.Empty);
        });

        TestConsole console = new();
        int exitCode = await KernCliApp.RunAsync(
            ["verify", "--project", _csprojPath, "--json"],
            console,
            TimeProvider.System,
            runner,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal(2, verifyCalls);
        Assert.Contains(recordedArgs, static a => a.Contains("add") && a.Contains("Kern.Verify") && a.Contains("0.0.1"));

        string updatedAppOptions = await File.ReadAllTextAsync(appOptionsPath, TestContext.Current.CancellationToken);
        Assert.Contains("using Kern.Verify;", updatedAppOptions, StringComparison.Ordinal);
        Assert.Contains("new KernVerifyPackage()", updatedAppOptions, StringComparison.Ordinal);

        using JsonDocument doc = JsonDocument.Parse(console.Output);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("appReport").GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task KernVerifyReportsFailureWhenAutoInstallFails()
    {
        FakeProcessRunner runner = new(static (_, args, _) =>
        {
            if (args.Contains("verify"))
            {
                return new ProcessCommandResult(1, "Command 'verify' is not defined.", string.Empty);
            }

            if (args.Contains("add"))
            {
                return new ProcessCommandResult(1, string.Empty, "error NU1101: Unable to find package Kern.Verify.");
            }

            return new ProcessCommandResult(0, "ok", string.Empty);
        });

        TestConsole console = new();
        int exitCode = await KernCliApp.RunAsync(
            ["verify", "--project", _csprojPath, "--json"],
            console,
            TimeProvider.System,
            runner,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        using JsonDocument doc = JsonDocument.Parse(console.Output);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
        string? appOutput = doc.RootElement.GetProperty("appOutput").GetString();
        Assert.NotNull(appOutput);
        Assert.Contains("Failed to install Kern.Verify", appOutput, StringComparison.Ordinal);
    }

    private sealed class FakeProcessRunner : IProcessCommandRunner
    {
        private readonly Func<string, IReadOnlyList<string>, string, ProcessCommandResult> _handler;

        public FakeProcessRunner(Func<string, IReadOnlyList<string>, string, ProcessCommandResult> handler)
        {
            _handler = handler;
        }

        public Task<ProcessCommandResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_handler(fileName, arguments, workingDirectory));
        }
    }
}
