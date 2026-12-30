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
    public async Task KernVerifyShowsActionableGuidanceWhenAppDoesNotInstallKernVerify()
    {
        FakeProcessRunner runner = new(static (_, args, _) =>
            args.Contains("verify")
                ? new ProcessCommandResult(1, "Command 'verify' is not defined.\nRun list to see available commands.", string.Empty)
                : new ProcessCommandResult(0, "ok", string.Empty));

        TestConsole console = new();
        int exitCode = await KernCliApp.RunAsync(
            ["verify", "--project", _csprojPath],
            console,
            TimeProvider.System,
            runner,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Contains("Kern.Verify Not Installed", console.Output, StringComparison.Ordinal);
        Assert.Contains("dotnet add package Kern.Verify", console.Output, StringComparison.Ordinal);
        Assert.Contains("kern verify --static-only", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KernVerifyJsonReportIncludesActionableGuidanceWhenAppDoesNotInstallKernVerify()
    {
        FakeProcessRunner runner = new(static (_, args, _) =>
            args.Contains("verify")
                ? new ProcessCommandResult(1, "Command 'verify' is not defined.", string.Empty)
                : new ProcessCommandResult(0, "ok", string.Empty));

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
        Assert.Contains("dotnet add package Kern.Verify", appOutput, StringComparison.Ordinal);
        Assert.Contains("kern verify --static-only", appOutput, StringComparison.Ordinal);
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
