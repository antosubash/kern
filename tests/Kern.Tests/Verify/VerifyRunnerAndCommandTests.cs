using System.Text.Json;
using Kern.Core;
using Kern.Playground.Bootstrap;
using Kern.Verify;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests.Verify;

public sealed class VerifyRunnerAndCommandTests
{
    [Fact]
    public async Task VerifyCommandRunsBuiltInAndFeatureChecksAndEmitsJsonReport()
    {
        TestConsole console = new();
        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));

        KernOptions options = new()
        {
            AppName = "Verify Test App",
            Console = console,
            TimeProvider = timeProvider,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Routes.Api = static api =>
        {
            api.MapGet("/ping", static () => Results.Ok(new { pong = true }));
        };

        options.Packages.Add(new KernVerifyPackage(static verify =>
        {
            verify.AddCheck(
                "ping",
                "ping:returns-ok",
                "Verifies GET /api/ping returns 200",
                static async (ctx, ct) =>
                {
                    using HttpResponseMessage response = await ctx.Http.GetAsync(
                        new Uri("/api/ping", UriKind.Relative),
                        ct);
                    return response.IsSuccessStatusCode
                        ? VerifyOutcome.Pass("Ping succeeded.")
                        : VerifyOutcome.Fail($"Unexpected status {(int)response.StatusCode}");
                });
        }));

        int exitCode = await KernApp.RunAsync(["verify", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);

        using JsonDocument doc = JsonDocument.Parse(console.Output);
        JsonElement root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("passed").GetBoolean());
        Assert.Equal("in-process", root.GetProperty("target").GetString());
        Assert.Equal(0, root.GetProperty("summary").GetProperty("failed").GetInt32());
        Assert.Contains(
            root.GetProperty("checks").EnumerateArray(),
            static c => c.GetProperty("name").GetString() == "ping:returns-ok"
                && c.GetProperty("status").GetString() == "Passed");
    }

    [Fact]
    public async Task VerifyCommandRefusesUnknownFeatureAndUnknownFlagsWithExitCode2()
    {
        TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Verify CLI Errors",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Packages.Add(new KernVerifyPackage());

        int unknownFeatureExit = await KernApp.RunAsync(
            ["verify", "--feature", "does-not-exist"],
            options,
            TestContext.Current.CancellationToken);
        Assert.Equal(2, unknownFeatureExit);
        Assert.Contains("does-not-exist", console.Output, StringComparison.Ordinal);

        TestConsole console2 = new();
        options.Console = console2;
        int unknownFlagExit = await KernApp.RunAsync(
            ["verify", "--bogus-flag"],
            options,
            TestContext.Current.CancellationToken);
        Assert.Equal(2, unknownFlagExit);
        Assert.Contains("--bogus-flag", console2.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyCommandCapturesUnhandledExceptionsAsFailedChecksWithRedaction()
    {
        TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Verify Exception Test",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };

        options.Packages.Add(new KernVerifyPackage(static verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.AddCheck(
                "broken",
                "broken:throws",
                "Always throws with a secret in the exception message",
                static (_, _) => throw new InvalidOperationException("Failed connecting with Password=top-secret-db-pass;"));
        }));

        int exitCode = await KernApp.RunAsync(["verify", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("top-secret-db-pass", console.Output, StringComparison.Ordinal);
        Assert.Contains(VerifySecretRedactor.RedactedPlaceholder, console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyCommandListPrintsRegisteredVerifiersWithoutExecutingThem()
    {
        bool executed = false;
        TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Verify List Test",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };

        options.Packages.Add(new KernVerifyPackage(verify =>
        {
            verify.AddCheck("billing", "billing:check", "Checks billing", (_, _) =>
            {
                executed = true;
                return Task.FromResult(VerifyOutcome.Pass("ok"));
            });
        }));

        int exitCode = await KernApp.RunAsync(["verify", "--list", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.False(executed);
        Assert.Contains("billing:check", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlaygroundVerifyCommandPassesEndToEndIncludingAuthMatrix()
    {
        TestConsole console = new();
        KernOptions options = AppOptions.Create();
        options.Console = console;
        options.EnableStaticAssets = false;
        PlaygroundStaticFilesHelper.ConfigurePlaygroundStaticFiles(options);

        int exitCode = await KernApp.RunAsync(["verify", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);

        using JsonDocument doc = JsonDocument.Parse(console.Output);
        JsonElement root = doc.RootElement;
        Assert.True(root.GetProperty("passed").GetBoolean());
        Assert.Contains(
            root.GetProperty("checks").EnumerateArray(),
            static c => c.GetProperty("name").GetString() == "framework:auth-matrix"
                && c.GetProperty("status").GetString() == "Passed");
        Assert.Contains(
            root.GetProperty("checks").EnumerateArray(),
            static c => c.GetProperty("name").GetString() == "tasks:api-roundtrip"
                && c.GetProperty("status").GetString() == "Passed");
    }
}
