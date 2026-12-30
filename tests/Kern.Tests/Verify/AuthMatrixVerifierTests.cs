using System.Security.Claims;
using Kern.Auth;
using Kern.Core;
using Kern.Verify;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Spectre.Console.Testing;

namespace Kern.Tests.Verify;

public sealed class AuthMatrixVerifierTests
{
    [Fact]
    public async Task AuthMatrixVerifiesAnonymousAuthenticatedRoleProtectedAndProtocolSpecificRoutes()
    {
        KernOptions options = CreateAuthApp(static verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.ConfigureAuthMatrix(static matrix =>
            {
                matrix.RequireCompleteCoverage = true;
                matrix.AddPersona("member", static p =>
                {
                    p.UserId = "u-member";
                    p.Roles.Add("Member");
                });
                matrix.AddPersona("admin", static p =>
                {
                    p.UserId = "u-admin";
                    p.Roles.Add("Admin");
                });

                matrix.AllowAnonymous("GET", "/public", expectedStatus: StatusCodes.Status200OK);
                matrix.RequireAuthenticated("GET", "/dashboard", expectedStatus: StatusCodes.Status200OK);
                matrix.RequireAuthenticated("GET", "/inertia-page", expectedStatus: StatusCodes.Status200OK, expectInertia: true);
                matrix.RequireAuthenticated("GET", "/api/profile", expectedStatus: StatusCodes.Status200OK);
                matrix.RequireRoles("GET", "/api/admin/stats", ["Admin"], expectedStatus: StatusCodes.Status200OK);
            });
        });

        TestConsole console = new();
        options.Console = console;

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Contains("Verification Passed", console.Output, StringComparison.Ordinal);
        Assert.Contains("Endpoint Auth & Role Matrix", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthMatrixFailsClosedWhenAnEndpointIsMissingFromMatrix()
    {
        KernOptions options = CreateAuthApp(static verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.ConfigureAuthMatrix(static matrix =>
            {
                matrix.RequireCompleteCoverage = true;
                matrix.AddPersona("admin", static p =>
                {
                    p.UserId = "u-admin";
                    p.Roles.Add("Admin");
                });

                // Intentionally omit /api/admin/stats and others to verify fail-closed coverage.
                matrix.AllowAnonymous("GET", "/public", expectedStatus: StatusCodes.Status200OK);
            });
        });

        KernVerifyRunner runner = new(new KernVerifyOptions(), TimeProvider.System);
        _ = runner;

        TestConsole console = new();
        options.Console = console;

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Contains("Unclassified endpoint", console.Output, StringComparison.Ordinal);
        Assert.Contains("/api/admin/stats", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthMatrixFailsWhenProtectedRuleTargetsAnUnprotectedEndpoint()
    {
        KernOptions options = new()
        {
            AppName = "Unprotected Route Test",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Routes.Api = static api =>
        {
            // Forgot .RequireAuthorization()!
            api.MapGet("/secret", static () => Results.Ok("leaked"));
        };

        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernVerifyPackage(static verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.ConfigureAuthMatrix(static matrix =>
            {
                matrix.AddPersona("admin", static p =>
                {
                    p.UserId = "u-admin";
                    p.Roles.Add("Admin");
                });
                matrix.RequireRoles("GET", "/api/secret", ["Admin"], expectedStatus: StatusCodes.Status200OK);
            });
        }));

        TestConsole console = new();
        options.Console = console;

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Contains("no [Authorize]/RequireAuthorization() metadata", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthMatrixFailsWhenDeclaredRuleEndpointIsNotImplemented()
    {
        KernOptions options = new()
        {
            AppName = "Missing Route Test",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };

        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernVerifyPackage(static verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.ConfigureAuthMatrix(static matrix =>
            {
                matrix.RequireCompleteCoverage = false;
                matrix.AddPersona("admin", static p =>
                {
                    p.UserId = "u-admin";
                    p.Roles.Add("Admin");
                });
                matrix.RequireRoles("GET", "/api/not-implemented", ["Admin"]);
            });
        }));

        TestConsole console = new();
        options.Console = console;

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Contains("not registered in EndpointDataSource", console.Output, StringComparison.Ordinal);
    }

    private static KernOptions CreateAuthApp(Action<KernVerifyOptions> configureVerify)
    {
        KernOptions options = new()
        {
            AppName = "Auth Matrix App",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Routes.Web = static web =>
        {
            web.MapGet("/public", static () => Results.Ok("public"));
            web.MapGet("/dashboard", static () => Results.Ok("dashboard")).RequireAuthorization();
            web.MapGet("/inertia-page", static () => Results.Ok(new { page = "dashboard" })).RequireAuthorization();
        };
        options.Routes.Api = static api =>
        {
            api.MapGet("/profile", static (ClaimsPrincipal user) => Results.Ok(new { name = user.Identity?.Name }))
                .RequireAuthorization();
            api.MapGet("/admin/stats", static () => Results.Ok(new { ok = true }))
                .RequireAuthorization(static policy => policy.RequireRole("Admin"));
        };

        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernVerifyPackage(configureVerify));
        return options;
    }
}
