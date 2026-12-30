using Kern.Cli;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class CliMakeCommandsTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MakeHandler_WithoutKernVerify_CreatesHandlerAndStubVerifierAndPrintsSnippet()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await WriteCsprojAsync(tempDir, "ShopApp.csproj", "Shop.App", includeVerify: false, TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:handler", "OrderItems", "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string handlerPath = Path.Combine(tempDir, "Handlers/OrderItems/OrderItemsHandler.cs");
            string verifierPath = Path.Combine(tempDir, "Verify/OrderItemsVerifier.cs");
            Assert.True(File.Exists(handlerPath));
            Assert.True(File.Exists(verifierPath));

            string handler = await File.ReadAllTextAsync(handlerPath, TestContext.Current.CancellationToken);
            string verifier = await File.ReadAllTextAsync(verifierPath, TestContext.Current.CancellationToken);

            Assert.Contains("namespace Shop.App.Handlers.OrderItems;", handler, StringComparison.Ordinal);
            Assert.Contains("public static class OrderItemsHandler", handler, StringComparison.Ordinal);
            Assert.Contains("order-items", handler, StringComparison.Ordinal);
            Assert.EndsWith("\n", handler, StringComparison.Ordinal);

            Assert.Contains("namespace Shop.App.Verify;", verifier, StringComparison.Ordinal);
            Assert.DoesNotContain("using Kern.Verify;", verifier, StringComparison.Ordinal);
            Assert.Contains("public static class OrderItemsVerifier", verifier, StringComparison.Ordinal);
            Assert.Contains("CheckAsync(HttpClient httpClient", verifier, StringComparison.Ordinal);
            Assert.EndsWith("\n", verifier, StringComparison.Ordinal);

            Assert.Contains("endpoints.MapGet(\"/order-items\", OrderItemsHandler.List)", console.Output, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task MakeHandler_WithKernVerifyPackageReference_CreatesIKernVerifier()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await WriteCsprojAsync(tempDir, "VerifyApp.csproj", null, includeVerify: true, TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:handler", "Orders", "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string verifier = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "Verify/OrdersVerifier.cs"),
                TestContext.Current.CancellationToken);

            Assert.Contains("using Kern.Verify;", verifier, StringComparison.Ordinal);
            Assert.Contains("public sealed class OrdersVerifier : IKernVerifier", verifier, StringComparison.Ordinal);
            Assert.Contains("namespace VerifyApp.Verify;", verifier, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task MakeHandler_WithKernVerifyProjectReference_CreatesIKernVerifier()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            string csproj = """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <ItemGroup>
                    <ProjectReference Include="..\..\src\Kern.Verify\Kern.Verify.csproj" />
                  </ItemGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "Sample.App.csproj"),
                csproj,
                TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:handler", "Invoices", "-p", Path.Combine(tempDir, "Sample.App.csproj")],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string verifier = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "Verify/InvoicesVerifier.cs"),
                TestContext.Current.CancellationToken);

            Assert.Contains("using Kern.Verify;", verifier, StringComparison.Ordinal);
            Assert.Contains("namespace Sample.App.Verify;", verifier, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task MakeJob_CreatesTypedJobAndHandler()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await WriteCsprojAsync(tempDir, "WorkerApp.csproj", "Worker.App", includeVerify: false, TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:job", "SendWelcome", "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string jobPath = Path.Combine(tempDir, "Jobs/SendWelcomeJob.cs");
            Assert.True(File.Exists(jobPath));

            string content = await File.ReadAllTextAsync(jobPath, TestContext.Current.CancellationToken);
            Assert.Contains("namespace Worker.App.Jobs;", content, StringComparison.Ordinal);
            Assert.Contains("public sealed record SendWelcomeJob(string Payload) : IKernJob;", content, StringComparison.Ordinal);
            Assert.Contains("public sealed partial class SendWelcomeJobHandler : IKernJobHandler<SendWelcomeJob>", content, StringComparison.Ordinal);
            Assert.Contains("RegisterJob<SendWelcomeJob, SendWelcomeJobHandler>(name: \"app.send-welcome\")", console.Output, StringComparison.Ordinal);
            AssertFileWithinLineCap(jobPath);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task MakeWorkflow_CreatesTypedWorkflowAndHandler()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await WriteCsprojAsync(tempDir, "FlowApp.csproj", "Flow.App", includeVerify: false, TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:workflow", "OrderApproval", "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string workflowPath = Path.Combine(tempDir, "Workflows/OrderApprovalWorkflow.cs");
            Assert.True(File.Exists(workflowPath));

            string content = await File.ReadAllTextAsync(workflowPath, TestContext.Current.CancellationToken);
            Assert.Contains("namespace Flow.App.Workflows;", content, StringComparison.Ordinal);
            Assert.Contains("public sealed record OrderApprovalWorkflow(string Subject) : IKernWorkflow;", content, StringComparison.Ordinal);
            Assert.Contains("public sealed partial class OrderApprovalWorkflowHandler : IKernWorkflowHandler<OrderApprovalWorkflow>", content, StringComparison.Ordinal);
            Assert.Contains("RegisterWorkflow<OrderApprovalWorkflow, OrderApprovalWorkflowHandler>(name: \"app.order-approval\")", console.Output, StringComparison.Ordinal);
            AssertFileWithinLineCap(workflowPath);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task MakePackage_CreatesPackageOptionsAndValidator()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await WriteCsprojAsync(tempDir, "PkgApp.csproj", "Pkg.App", includeVerify: false, TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:package", "Billing", "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string packagePath = Path.Combine(tempDir, "Packages/BillingPackage.cs");
            string optionsPath = Path.Combine(tempDir, "Packages/BillingOptions.cs");
            string validatorPath = Path.Combine(tempDir, "Packages/BillingValidator.cs");

            Assert.True(File.Exists(packagePath));
            Assert.True(File.Exists(optionsPath));
            Assert.True(File.Exists(validatorPath));

            string packageContent = await File.ReadAllTextAsync(packagePath, TestContext.Current.CancellationToken);
            Assert.Contains("public sealed class BillingPackage : IKernPackage", packageContent, StringComparison.Ordinal);
            Assert.Contains("app.OnAfterRegister", packageContent, StringComparison.Ordinal);
            Assert.Contains("registrar.AddProblem(error);", packageContent, StringComparison.Ordinal);
            Assert.Contains("options.Packages.Add(new BillingPackage());", console.Output, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Theory]
    [InlineData("make:handler", "")]
    [InlineData("make:handler", "   ")]
    [InlineData("make:handler", "123Orders")]
    [InlineData("make:job", "bad-name")]
    [InlineData("make:workflow", "bad.name")]
    [InlineData("make:package", "../Evil")]
    [InlineData("make:handler", "Sub/Orders")]
    [InlineData("make:handler", "Sub\\Orders")]
    [InlineData("make:handler", "class")]
    [InlineData("make:job", "namespace")]
    [InlineData("make:workflow", "async")]
    [InlineData("make:package", "record")]
    [InlineData("make:handler", "var")]
    [InlineData("make:handler", "required")]
    [InlineData("make:handler", "file")]
    [InlineData("make:handler", "dynamic")]
    [InlineData("make:handler", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Make_RejectsInvalidIdentifiersKeywordsTraversalAndTooLongNames(string command, string name)
    {
        string tempDir = CreateTempDirectory();
        try
        {
            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                [command, name, "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Empty(Directory.EnumerateFileSystemEntries(tempDir));
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Theory]
    [InlineData("make:handler")]
    [InlineData("make:job")]
    [InlineData("make:workflow")]
    [InlineData("make:package")]
    public async Task Make_RejectsUnknownFlag(string command)
    {
        string tempDir = CreateTempDirectory();
        try
        {
            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                [command, "Orders", "-o", tempDir, "--bogus"],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.NotEqual(0, exitCode);
            Assert.Empty(Directory.EnumerateFileSystemEntries(tempDir));
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task MakePackage_RefusesPartialOverwriteWithoutForceAndAllowsWithForce()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await WriteCsprojAsync(tempDir, "PkgApp.csproj", "Pkg.App", includeVerify: false, TestContext.Current.CancellationToken);
            string optionsPath = Path.Combine(tempDir, "Packages/BillingOptions.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(optionsPath)!);
            await File.WriteAllTextAsync(optionsPath, "// keep me\n", TestContext.Current.CancellationToken);

            using TestConsole refuseConsole = CreateConsole();
            int refusedExit = await KernCliApp.RunAsync(
                ["make:package", "Billing", "-o", tempDir],
                refuseConsole,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(1, refusedExit);
            Assert.Contains("--force", refuseConsole.Output, StringComparison.Ordinal);
            Assert.Equal("// keep me\n", await File.ReadAllTextAsync(optionsPath, TestContext.Current.CancellationToken));
            Assert.False(File.Exists(Path.Combine(tempDir, "Packages/BillingPackage.cs")));
            Assert.False(File.Exists(Path.Combine(tempDir, "Packages/BillingValidator.cs")));

            using TestConsole forceConsole = CreateConsole();
            int forcedExit = await KernCliApp.RunAsync(
                ["make:package", "Billing", "-o", tempDir, "--force"],
                forceConsole,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, forcedExit);
            Assert.Contains("public sealed class BillingOptions", await File.ReadAllTextAsync(optionsPath, TestContext.Current.CancellationToken), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(tempDir, "Packages/BillingPackage.cs")));
            Assert.True(File.Exists(Path.Combine(tempDir, "Packages/BillingValidator.cs")));
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task Make_WithMultipleCsprojInOutputDirectory_ExitsOne()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await WriteCsprojAsync(tempDir, "One.csproj", "One", includeVerify: false, TestContext.Current.CancellationToken);
            await WriteCsprojAsync(tempDir, "Two.csproj", "Two", includeVerify: false, TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:job", "Sync", "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Contains("Multiple .csproj", console.Output, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Fact]
    public async Task Make_OutputDirectoryWithoutCsproj_DerivesNamespaceFromDirectoryName()
    {
        string rootTemp = CreateTempDirectory();
        string outputDir = Path.Combine(rootTemp, "my-service");
        try
        {
            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:job", "Cleanup", "-o", outputDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string jobContent = await File.ReadAllTextAsync(
                Path.Combine(outputDir, "Jobs/CleanupJob.cs"),
                TestContext.Current.CancellationToken);
            Assert.Contains("namespace MyService.Jobs;", jobContent, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(rootTemp);
        }
    }

    [Fact]
    public async Task Make_WithMsBuildPropertyInRootNamespace_FallsBackToProjectFileName()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await WriteCsprojAsync(
                tempDir,
                "Billing.App.csproj",
                "$(MSBuildProjectName)",
                includeVerify: false,
                TestContext.Current.CancellationToken);

            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:job", "Reconcile", "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string jobContent = await File.ReadAllTextAsync(
                Path.Combine(tempDir, "Jobs/ReconcileJob.cs"),
                TestContext.Current.CancellationToken);
            Assert.Contains("namespace Billing.App.Jobs;", jobContent, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    [Theory]
    [InlineData("Orders", "orders")]
    [InlineData("OrderItems", "order-items")]
    [InlineData("APIKey", "api-key")]
    [InlineData("Order_Item", "order-item")]
    [InlineData("V2Sync", "v2-sync")]
    public async Task MakeHandler_FormatsKebabCaseRouteSlugs(string input, string expected)
    {
        string tempDir = CreateTempDirectory();
        try
        {
            using TestConsole console = CreateConsole();
            int exitCode = await KernCliApp.RunAsync(
                ["make:handler", input, "-o", tempDir],
                console,
                new FakeTimeProvider(_fixedNow),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            string handler = await File.ReadAllTextAsync(
                Path.Combine(tempDir, $"Handlers/{input}/{input}Handler.cs"),
                TestContext.Current.CancellationToken);
            Assert.Contains($"resource = \"{expected}\"", handler, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectoryIfExists(tempDir);
        }
    }

    private static async Task WriteCsprojAsync(
        string directory,
        string fileName,
        string? rootNamespace,
        bool includeVerify,
        CancellationToken cancellationToken)
    {
        string nsElement = rootNamespace is null ? string.Empty : $"    <RootNamespace>{rootNamespace}</RootNamespace>\n";
        string verifyElement = includeVerify
            ? "    <PackageReference Include=\"Kern.Verify\" Version=\"0.0.1\" />\n"
            : string.Empty;

        string xml = $"""
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
            {nsElement}  </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Kern.Core" Version="0.0.1" />
            {verifyElement}  </ItemGroup>
            </Project>
            """;

        await File.WriteAllTextAsync(Path.Combine(directory, fileName), xml, cancellationToken);
    }

    private static void AssertFileWithinLineCap(string path)
    {
        int lineCount = File.ReadLines(path).Count();
        Assert.InRange(lineCount, 1, 600);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"kern-cli-make-{Guid.NewGuid():N}");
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
