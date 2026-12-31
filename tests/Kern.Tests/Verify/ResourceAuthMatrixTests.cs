using System.Security.Claims;
using Kern.Auth;
using Kern.Core;
using Kern.Core.Authorization;
using Kern.Verify;
using Microsoft.AspNetCore.Http;
using Spectre.Console.Testing;

namespace Kern.Tests.Verify;

public sealed class ResourceAuthMatrixTests
{
    [Fact]
    public async Task ResourceAuthMatrix_PassesWhenAllPersonaResourceActionExpectationsMatch()
    {
        KernOptions options = CreateApp(static matrix =>
        {
            matrix.AddResourcePolicy(
                "item:owned",
                "edit",
                "item.edit",
                static (_, _) => Task.FromResult<object?>(new OwnedItem("u-owner")),
                static expect =>
                {
                    expect[VerifyPersona.AnonymousName] = false;
                    expect["owner"] = true;
                    expect["other"] = false;
                    expect["admin"] = true;
                });
        });

        TestConsole console = new();
        options.Console = console;

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth"], options, TestContext.Current.CancellationToken);
        Assert.Equal(0, exitCode);
        Assert.Contains("Verification Passed", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResourceAuthMatrix_FailsClosedWhenAnyPersonaExpectationIsMissing()
    {
        KernOptions options = CreateApp(static matrix =>
        {
            matrix.AddResourcePolicy(
                "item:owned",
                "edit",
                "item.edit",
                static (_, _) => Task.FromResult<object?>(new OwnedItem("u-owner")),
                static expect =>
                {
                    expect["owner"] = true;
                    // Intentionally omit anonymous, other, admin!
                });
        });

        TestConsole console = new();
        options.Console = console;

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth", "--json"], options, TestContext.Current.CancellationToken);
        Assert.Equal(1, exitCode);
        Assert.Contains("Missing explicit expectation", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResourceAuthMatrix_FailsWhenExpectationIsViolated()
    {
        KernOptions options = CreateApp(static matrix =>
        {
            matrix.AddResourcePolicy(
                "item:owned",
                "edit",
                "item.edit",
                static (_, _) => Task.FromResult<object?>(new OwnedItem("u-owner")),
                static expect =>
                {
                    expect[VerifyPersona.AnonymousName] = false;
                    expect["owner"] = true;
                    expect["other"] = true; // Wrong expectation — policy denies non-owner.
                    expect["admin"] = true;
                });
        });

        TestConsole console = new();
        options.Console = console;

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth", "--json"], options, TestContext.Current.CancellationToken);
        Assert.Equal(1, exitCode);
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(console.Output);
        string[] reasons = [.. doc.RootElement
            .GetProperty("checks")[0]
            .GetProperty("matrixCells")
            .EnumerateArray()
            .Where(static cell => !cell.GetProperty("passed").GetBoolean())
            .Select(static cell => cell.GetProperty("reason").GetString() ?? string.Empty)];
        Assert.Contains(reasons, static r => r.Contains("Expected persona 'other' to be allowed", StringComparison.Ordinal) && r.Contains("denied access", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResourceAuthMatrix_FailsClosedWhenResourceFactoryReturnsNull()
    {
        KernOptions options = CreateApp(static matrix =>
        {
            matrix.AddResourcePolicy(
                "item:missing",
                "edit",
                "item.edit",
                static (_, _) => Task.FromResult<object?>(null),
                static expect =>
                {
                    expect[VerifyPersona.AnonymousName] = false;
                    expect["owner"] = false;
                    expect["other"] = false;
                    expect["admin"] = false;
                });
        });

        TestConsole console = new();
        options.Console = console;

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth", "--json"], options, TestContext.Current.CancellationToken);
        Assert.Equal(1, exitCode);
        Assert.Contains("ResourceFactory returned null", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_RejectsInvalidUnknownDuplicateAndNullResourceRules()
    {
        KernVerifyOptions options = new();
        options.ConfigureAuthMatrix(static matrix =>
        {
            matrix.AddPersona("owner", static p => p.UserId = "u-owner");

            matrix.ResourceRules.Add(new ResourceAuthMatrixRule
            {
                Resource = "   ",
                Action = "edit",
                Policy = "item.edit",
                ResourceFactory = static (_, _) => Task.FromResult<object?>(new OwnedItem("u-owner")),
            });

            ResourceAuthMatrixRule validRule = new()
            {
                Resource = "item",
                Action = "edit",
                Policy = "item.edit",
                ResourceFactory = static (_, _) => Task.FromResult<object?>(new OwnedItem("u-owner")),
            };
            validRule.PersonaExpectations["ghost-persona"] = true;
            matrix.ResourceRules.Add(validRule);

            matrix.ResourceRules.Add(new ResourceAuthMatrixRule
            {
                Resource = "item",
                Action = "edit",
                Policy = "   ",
                ResourceFactory = null,
            });
        });

        IReadOnlyList<string> errors = KernVerifyValidator.CollectErrors(options);
        Assert.Contains(errors, static e => e.Contains("Resource must be non-blank", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("unknown persona 'ghost-persona'", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("Duplicate AuthMatrix resource rule", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("Policy:", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("ResourceFactory must not be null", StringComparison.Ordinal));
    }

    private static KernOptions CreateApp(Action<KernAuthMatrixOptions> configureMatrix)
    {
        KernOptions options = new()
        {
            AppName = "Resource Matrix Test",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
            ConfigureServices = static services =>
            {
                services.AddKernResourcePolicy<OwnedItem>(
                    "item.edit",
                    static (ctx, item) => ctx.User.IsInRole("Admin")
                        || string.Equals(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), item.OwnerId, StringComparison.Ordinal));
            },
        };
        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernVerifyPackage(verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.ConfigureAuthMatrix(matrix =>
            {
                matrix.RequireCompleteCoverage = false;
                matrix.AddPersona("owner", static p =>
                {
                    p.UserId = "u-owner";
                    p.Roles.Add("Member");
                });
                matrix.AddPersona("other", static p =>
                {
                    p.UserId = "u-other";
                    p.Roles.Add("Member");
                });
                matrix.AddPersona("admin", static p =>
                {
                    p.UserId = "u-admin";
                    p.Roles.Add("Admin");
                });

                configureMatrix(matrix);
            });
        }));

        return options;
    }

    private sealed record OwnedItem(string OwnerId);
}
