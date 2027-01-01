using System.Diagnostics;
using Kern.Cli;
using Kern.Cli.Commands;
using Kern.Cli.Scaffolding;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class CliExtendedScaffoldingTests
{
    [Fact]
    public async Task MakeExtendedCommands_GenerateExpectedFilesAndSnippets()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-make-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "DemoApp.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><RootNamespace>DemoApp</RootNamespace></PropertyGroup></Project>",
                cancellationToken);

            (string Command, string Name, string ExpectedRelativePath, string ExpectedMarker)[] cases =
            [
                ("make:factory", "Order", "Tests/Factories/OrderFactory.cs", "KernFactory<OrderModel>"),
                ("make:policy", "Order", "Authorization/OrderAuthorizationHandler.cs", "AuthorizationHandler<OperationAuthorizationRequirement, OrderResource>"),
                ("make:notification", "OrderShipped", "Notifications/OrderShippedNotification.cs", "INotification"),
                ("make:job-middleware", "AuditLogging", "Jobs/Middleware/AuditLoggingJobMiddleware.cs", "IKernJobMiddleware"),
            ];

            foreach ((string command, string name, string expectedRelativePath, string expectedMarker) in cases)
            {
                TestConsole console = new();
                FakeTimeProvider timeProvider = new();

                int exitCode = await KernCliApp.RunAsync(
                    [command, name, "--output", tempDir],
                    console,
                    timeProvider,
                    cancellationToken);

                Assert.Equal(0, exitCode);

                string fullPath = Path.Combine(tempDir, expectedRelativePath);
                Assert.True(File.Exists(fullPath), $"Expected '{expectedRelativePath}' to be created by '{command}'.");

                string content = await File.ReadAllTextAsync(fullPath, cancellationToken);
                Assert.Contains(expectedMarker, content, StringComparison.Ordinal);
                Assert.Contains("namespace DemoApp.", content, StringComparison.Ordinal);
            }

            // Duplicate without --force must fail loudly (Rule 11).
            TestConsole duplicateConsole = new();
            int duplicateExit = await KernCliApp.RunAsync(
                ["make:factory", "Order", "--output", tempDir],
                duplicateConsole,
                new FakeTimeProvider(),
                cancellationToken);
            Assert.Equal(1, duplicateExit);
            Assert.Contains("--force", duplicateConsole.Output, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task NewCommand_FullPreset_WiresAllBatteriesAndPassesValidation()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-preset-full-{Guid.NewGuid():N}");

        try
        {
            TestConsole console = new();
            int exitCode = await KernCliApp.RunAsync(
                ["new", "FullApp", "--template", "ssr", "--preset", "full", "--output", tempDir],
                console,
                new FakeTimeProvider(),
                cancellationToken);

            Assert.Equal(0, exitCode);

            string csproj = await File.ReadAllTextAsync(Path.Combine(tempDir, "FullApp.csproj"), cancellationToken);
            string appOptions = await File.ReadAllTextAsync(Path.Combine(tempDir, "Bootstrap", "AppOptions.cs"), cancellationToken);

            foreach (string package in new[]
            {
                "Kern.Data", "Kern.Jobs", "Kern.Auth", "Kern.Realtime", "Kern.AI",
                "Kern.Redis", "Kern.Storage", "Kern.Mail", "Kern.Admin",
            })
            {
                Assert.Contains($"Include=\"{package}\"", csproj, StringComparison.Ordinal);
            }

            Assert.Contains("new KernRedisPackage(", appOptions, StringComparison.Ordinal);
            Assert.Contains("new KernStoragePackage(", appOptions, StringComparison.Ordinal);
            Assert.Contains("new KernMailPackage(", appOptions, StringComparison.Ordinal);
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
    [InlineData("unknown")]
    [InlineData("   ")]
    [InlineData("saas")]
    public async Task NewCommand_InvalidPreset_FailsLoudly(string invalidPreset)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-preset-bad-{Guid.NewGuid():N}");

        try
        {
            TestConsole console = new();
            int exitCode = await KernCliApp.RunAsync(
                ["new", "BadPresetApp", "--template", "ssr", "--preset", invalidPreset, "--output", tempDir],
                console,
                new FakeTimeProvider(),
                cancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Contains("Unsupported preset", console.Output, StringComparison.Ordinal);
            Assert.False(Directory.Exists(tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void DevCommand_TypeRegenerationHelpers_FilterPathsAndDetectPlaygroundCommand()
    {
        Assert.True(DevCommand.ShouldTriggerTypeRegeneration("Models/TaskProps.cs"));
        Assert.True(DevCommand.ShouldTriggerTypeRegeneration("Routes\\AppRoutes.cs"));
        Assert.False(DevCommand.ShouldTriggerTypeRegeneration("bin/Debug/net11.0/Foo.cs"));
        Assert.False(DevCommand.ShouldTriggerTypeRegeneration("obj/Debug/net11.0/Generated.cs"));
        Assert.False(DevCommand.ShouldTriggerTypeRegeneration("node_modules/pkg/index.cs"));
        Assert.False(DevCommand.ShouldTriggerTypeRegeneration("wwwroot/app.cs"));
        Assert.False(DevCommand.ShouldTriggerTypeRegeneration("Resources/js/app.tsx"));
        Assert.False(DevCommand.ShouldTriggerTypeRegeneration("   "));
        Assert.False(DevCommand.ShouldTriggerTypeRegeneration(null));

        ProcessStartInfo startInfo = DevCommand.CreateTypesGenerateStartInfo("/app/MyApp.csproj", "/app");
        Assert.Equal("dotnet", startInfo.FileName);
        Assert.Equal(
            ["run", "--no-launch-profile", "--project", "/app/MyApp.csproj", "--", "types:generate"],
            startInfo.ArgumentList);

        string playgroundDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "samples", "Kern.Playground"));
        Assert.True(DevCommand.HasTypesGenerateCommand(playgroundDir));
    }
}
