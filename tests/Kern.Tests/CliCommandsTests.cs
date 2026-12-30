using Kern.Cli;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class CliCommandsTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _infoArgs = ["info"];
    private static readonly string[] _helpArgs = ["--help"];
    private static readonly string[] _bogusFlagArgs = ["--bogus"];
    private static readonly string[] _infoBogusArgs = ["info", "--bogus"];
    private static readonly string[] _unknownTemplateArgs = ["new", "valid-app", "--template", "unknown"];

    [Fact]
    public async Task Info_ExitsZeroAndDisplaysVersionAndDotNetInfo()
    {
        using TestConsole console = CreateConsole();
        FakeTimeProvider timeProvider = new(_fixedNow);

        int exitCode = await KernCliApp.RunAsync(
            _infoArgs,
            console,
            timeProvider,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Contains("Kern Version", console.Output, StringComparison.Ordinal);
        Assert.Contains(".NET Runtime", console.Output, StringComparison.Ordinal);
        Assert.Contains(".NET SDK", console.Output, StringComparison.Ordinal);
        Assert.Contains("2026-12-30 12:00:00 UTC", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_ExitsZeroAndListsBuiltInCommands()
    {
        using TestConsole console = CreateConsole();
        FakeTimeProvider timeProvider = new(_fixedNow);

        int exitCode = await KernCliApp.RunAsync(
            _helpArgs,
            console,
            timeProvider,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Contains("new", console.Output, StringComparison.Ordinal);
        Assert.Contains("dev", console.Output, StringComparison.Ordinal);
        Assert.Contains("info", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownTopLevelFlag_ExitsOne()
    {
        using TestConsole console = CreateConsole();
        FakeTimeProvider timeProvider = new(_fixedNow);

        int exitCode = await KernCliApp.RunAsync(
            _bogusFlagArgs,
            console,
            timeProvider,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Contains("--bogus", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InfoWithUnknownFlag_ExitsNonZero()
    {
        using TestConsole console = CreateConsole();
        FakeTimeProvider timeProvider = new(_fixedNow);

        int exitCode = await KernCliApp.RunAsync(
            _infoBogusArgs,
            console,
            timeProvider,
            TestContext.Current.CancellationToken);

        Assert.NotEqual(0, exitCode);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("123bad")]
    [InlineData("bad/name")]
    public async Task NewWithInvalidProjectName_ExitsOne(string projectName)
    {
        using TestConsole console = CreateConsole();
        FakeTimeProvider timeProvider = new(_fixedNow);

        int exitCode = await KernCliApp.RunAsync(
            ["new", projectName],
            console,
            timeProvider,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task NewWithUnknownTemplate_ExitsOne()
    {
        using TestConsole console = CreateConsole();
        FakeTimeProvider timeProvider = new(_fixedNow);

        int exitCode = await KernCliApp.RunAsync(
            _unknownTemplateArgs,
            console,
            timeProvider,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Contains("unknown", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NewIntoNonEmptyDirectoryWithoutForce_ExitsOne()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-cli-cmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "existing.txt"),
                "keep",
                TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            FakeTimeProvider timeProvider = new(_fixedNow);

            int exitCode = await KernCliApp.RunAsync(
                ["new", "existing-app", "-o", tempDir],
                console,
                timeProvider,
                TestContext.Current.CancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Contains("--force", console.Output, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(120);
        return console;
    }
}
