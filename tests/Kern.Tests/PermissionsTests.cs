using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Claims;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Core.Permissions;
using Kern.Core.Permissions.Commands;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class PermissionsTests
{
    private static readonly KernPermission _tasksRead = new("tasks.read");
    private static readonly KernPermission _tasksWrite = new("tasks.write");
    private static readonly KernPermission _tasksDelete = new("tasks.delete");
    private static readonly KernPermission _settingsManage = new("settings.manage");
    private static readonly KernRole _adminRole = new("Admin");
    private static readonly KernRole _memberRole = new("Member");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" tasks.read")]
    [InlineData("tasks.read ")]
    [InlineData("Tasks.Read")]
    [InlineData("tasks.*")]
    [InlineData("tasks..read")]
    [InlineData("tasks.read.")]
    [InlineData(".tasks.read")]
    [InlineData("tasks read")]
    [InlineData("tasks\nread")]
    public void TryValidatePermissionName_RejectsInvalidInputs(string? candidate)
    {
        Assert.False(KernPermissionValidation.TryValidatePermissionName(candidate, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryValidatePermissionName_RejectsOversizedName()
    {
        string oversized = new('a', KernPermissionValidation.MaxPermissionNameLength + 1);
        Assert.False(KernPermissionValidation.TryValidatePermissionName(oversized, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" Admin")]
    [InlineData("Admin Role")]
    [InlineData("Admin*")]
    [InlineData("Admin\0")]
    public void TryValidateRoleName_RejectsInvalidInputs(string? candidate)
    {
        Assert.False(KernPermissionValidation.TryValidateRoleName(candidate, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Options_CollectValidationErrors_AggregatesAllDeclarationProblems()
    {
        KernPermissionsOptions options = new()
        {
            CacheTtl = TimeSpan.Zero,
        };

        options
            .Register(KernPermission.Define("tasks.read", "Read tasks"))
            .Register(KernPermission.Define("tasks.read", "Duplicate"))
            .DeclareRole(_adminRole, role => role.Grant(_tasksDelete))
            .DeclareRole(_adminRole, role => role.Grant(_tasksRead));

        IReadOnlyList<string> errors = options.CollectValidationErrors();

        Assert.Contains(errors, static e => e.Contains("declared more than once", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("undeclared permission 'tasks.delete'", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("CacheTtl", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("Role 'Admin' is declared more than once", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InMemoryStore_EffectivePermissions_ExplicitDenyOverridesRoleAndAllow()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 8, 0, 0, TimeSpan.Zero));
        InMemoryPermissionStore store = new(clock);

        await store.UpsertRoleAsync(_memberRole, "Member", isSystem: true, [_tasksRead, _tasksWrite], TestContext.Current.CancellationToken);
        Assert.True(await store.AssignUserRoleAsync("user-1", _memberRole, TestContext.Current.CancellationToken));

        await store.SetUserPermissionAsync("user-1", _tasksDelete, PermissionEffect.Allow, TestContext.Current.CancellationToken);
        await store.SetUserPermissionAsync("user-1", _tasksWrite, PermissionEffect.Deny, TestContext.Current.CancellationToken);

        IReadOnlyList<KernPermission> effective = await store.GetUserEffectivePermissionsAsync("user-1", TestContext.Current.CancellationToken);

        Assert.Equal([_tasksDelete, _tasksRead], effective);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.DeleteRoleAsync(_memberRole, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Service_CacheInvalidatesImmediatelyOnMutations_AndIntersectsApiTokenScopes()
    {
        ServiceCollection services = new();
        services.AddKernCorePermissions(perms =>
        {
            perms.Register([
                new KernPermissionDescriptor(_tasksRead, "Read"),
                new KernPermissionDescriptor(_tasksWrite, "Write"),
                new KernPermissionDescriptor(_tasksDelete, "Delete"),
            ]);
            perms.DeclareRole(_memberRole, r => r.Grant(_tasksRead, _tasksWrite));
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernPermissionManager manager = sp.GetRequiredService<IKernPermissionManager>();
        IKernPermissionEvaluator evaluator = sp.GetRequiredService<IKernPermissionEvaluator>();
        await manager.SyncDeclaredRolesAsync(TestContext.Current.CancellationToken);

        Assert.True(await manager.AssignRoleAsync("user-42", _memberRole, TestContext.Current.CancellationToken));

        ClaimsPrincipal cookieUser = CreatePrincipal("user-42");
        Assert.True(await evaluator.HasAsync(cookieUser, _tasksRead, TestContext.Current.CancellationToken));
        Assert.True(await evaluator.HasAsync(cookieUser, _tasksWrite, TestContext.Current.CancellationToken));
        Assert.False(await evaluator.HasAsync(cookieUser, _tasksDelete, TestContext.Current.CancellationToken));

        // Explicit deny immediately invalidates cached effective permissions.
        await manager.DenyUserPermissionAsync("user-42", _tasksWrite, TestContext.Current.CancellationToken);
        Assert.False(await evaluator.HasAsync(cookieUser, _tasksWrite, TestContext.Current.CancellationToken));

        // Undeclared permission always fails closed.
        Assert.False(await evaluator.HasAsync(cookieUser, _settingsManage, TestContext.Current.CancellationToken));

        // API token with restricted scope cannot exercise ungranted permissions.
        ClaimsPrincipal scopedTokenUser = CreatePrincipal("user-42", apiTokenId: "tok-1", scopes: [_tasksRead.Name]);
        Assert.True(await evaluator.HasAsync(scopedTokenUser, _tasksRead, TestContext.Current.CancellationToken));
        Assert.False(await evaluator.HasAsync(scopedTokenUser, _tasksWrite, TestContext.Current.CancellationToken));

        // API token with no scopes gets nothing.
        ClaimsPrincipal emptyTokenUser = CreatePrincipal("user-42", apiTokenId: "tok-2", scopes: []);
        Assert.False(await evaluator.HasAsync(emptyTokenUser, _tasksRead, TestContext.Current.CancellationToken));

        // API token with wildcard scope inherits effective user permissions (still honoring deny).
        ClaimsPrincipal wildcardTokenUser = CreatePrincipal("user-42", apiTokenId: "tok-3", scopes: [KernPermissionsConstants.ApiTokenWildcardScope]);
        Assert.True(await evaluator.HasAsync(wildcardTokenUser, _tasksRead, TestContext.Current.CancellationToken));
        Assert.False(await evaluator.HasAsync(wildcardTokenUser, _tasksWrite, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Service_TelemetryRedactsUserIdsAndLabelsUndeclaredPermissions()
    {
        ConcurrentQueue<Activity> activities = new();
        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => source.Name == KernDiagnostics.PermissionsName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);

        ConcurrentQueue<(string Name, string Outcome)> metrics = new();
        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == KernDiagnostics.PermissionsName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string name = string.Empty;
            string outcome = string.Empty;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "kern.permission.name")
                {
                    name = tag.Value?.ToString() ?? string.Empty;
                }
                else if (tag.Key == "kern.permission.outcome")
                {
                    outcome = tag.Value?.ToString() ?? string.Empty;
                }
            }

            metrics.Enqueue((name, outcome));
        });
        meterListener.Start();

        ServiceCollection services = new();
        services.AddKernCorePermissions(perms => perms.Register(new KernPermissionDescriptor(_tasksRead)));
        await using ServiceProvider sp = services.BuildServiceProvider();

        IKernPermissionEvaluator evaluator = sp.GetRequiredService<IKernPermissionEvaluator>();
        ClaimsPrincipal user = CreatePrincipal("secret-user-email@example.com");

        Assert.False(await evaluator.HasAsync(user, _tasksRead, TestContext.Current.CancellationToken));
        Assert.False(await evaluator.HasAsync(user, _settingsManage, TestContext.Current.CancellationToken));

        Assert.Contains(metrics, static m => m.Name == "tasks.read" && m.Outcome == "denied");
        Assert.Contains(metrics, static m => m.Name == "undeclared" && m.Outcome == "denied");
        Assert.DoesNotContain(activities, static a =>
            a.TagObjects.Any(static t => t.Value?.ToString()?.Contains("secret-user-email", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task Endpoints_RequirePermission_EnforcesAuthorizationAndFailsClosed()
    {
        KernOptions options = new()
        {
            AppName = "Permissions Test App",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services =>
            {
                services.AddAuthentication(HeaderTestAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>(HeaderTestAuthHandler.SchemeName, static _ => { });
                services.AddKernCorePermissions(perms =>
                {
                    perms.Register([
                        new KernPermissionDescriptor(_tasksRead),
                        new KernPermissionDescriptor(_tasksWrite),
                        new KernPermissionDescriptor(_settingsManage),
                    ]);
                    perms.DeclareRole(_adminRole, r => r.GrantAllDeclared());
                    perms.DeclareRole(_memberRole, r => r.Grant(_tasksRead));
                });
            },
            ConfigureMiddleware = static app =>
            {
                app.UseAuthentication();
                app.UseAuthorization();
            },
        };

        options.Routes.Api = api =>
        {
            api.MapGet("/tasks", static () => Results.Ok("ok")).RequirePermission(_tasksRead);
            api.MapPost("/tasks", static () => Results.Ok("created")).RequireAnyPermission(_tasksWrite, _settingsManage);
            api.MapDelete("/tasks", static () => Results.Ok("deleted")).RequireAllPermissions(_tasksRead, _settingsManage);
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(TestContext.Current.CancellationToken);

        IKernPermissionManager manager = app.Services.GetRequiredService<IKernPermissionManager>();
        await manager.AssignRoleAsync("admin-1", _adminRole, TestContext.Current.CancellationToken);
        await manager.AssignRoleAsync("member-1", _memberRole, TestContext.Current.CancellationToken);

        using HttpClient client = app.GetTestClient();

        // Anonymous -> 401
        HttpResponseMessage anonResponse = await client.GetAsync(new Uri("/api/tasks", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonResponse.StatusCode);

        // Member -> allowed on GET /api/tasks, forbidden on POST /api/tasks and DELETE /api/tasks
        using HttpRequestMessage memberGet = new(HttpMethod.Get, "/api/tasks");
        memberGet.Headers.Add(HeaderTestAuthHandler.UserHeader, "member-1");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(memberGet, TestContext.Current.CancellationToken)).StatusCode);

        using HttpRequestMessage memberPost = new(HttpMethod.Post, "/api/tasks");
        memberPost.Headers.Add(HeaderTestAuthHandler.UserHeader, "member-1");
        HttpResponseMessage forbiddenPost = await client.SendAsync(memberPost, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenPost.StatusCode);
        string forbiddenBody = await forbiddenPost.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(_tasksWrite.Name, forbiddenBody, StringComparison.Ordinal);

        // Admin -> allowed on all
        using HttpRequestMessage adminDelete = new(HttpMethod.Delete, "/api/tasks");
        adminDelete.Headers.Add(HeaderTestAuthHandler.UserHeader, "admin-1");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(adminDelete, TestContext.Current.CancellationToken)).StatusCode);

        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void StartupValidation_FailsOnUndeclaredPermissionAndUnregisteredRegularPolicy()
    {
        KernOptions options = new()
        {
            AppName = "Invalid Permissions App",
            EnableStaticAssets = false,
            ConfigureServices = services =>
            {
                services.AddKernCorePermissions(perms => perms.Register(new KernPermissionDescriptor(_tasksRead)));
            },
        };

        options.Routes.Api = api =>
        {
            api.MapGet("/bad-perm", static () => Results.Ok()).RequirePermission(_settingsManage);
            api.MapGet("/bad-policy", static () => Results.Ok()).RequireAuthorization("MissingCustomPolicy");
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.Contains(ex.Errors, static e => e.Contains("settings.manage", StringComparison.Ordinal) && e.Contains("not declared", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("MissingCustomPolicy", StringComparison.Ordinal) && e.Contains("not registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CliCommands_ListRolesGrantRevoke_EnforceValidationAndRedaction()
    {
        KernOptions options = new()
        {
            AppName = "CLI Test App",
            EnableStaticAssets = false,
            ConfigureServices = services =>
            {
                services.AddKernCorePermissions(perms =>
                {
                    perms.Register([
                        new KernPermissionDescriptor(_tasksRead, "Read tasks"),
                        new KernPermissionDescriptor(_tasksWrite, "Write tasks"),
                    ]);
                    perms.DeclareRole(_memberRole, r => r.Grant(_tasksRead), description: "Standard member");
                });
            },
        };

        await using WebApplication app = KernApp.Build([], options);
        IKernPermissionManager manager = app.Services.GetRequiredService<IKernPermissionManager>();
        IKernPermissionEvaluator evaluator = app.Services.GetRequiredService<IKernPermissionEvaluator>();
        await manager.SyncDeclaredRolesAsync(TestContext.Current.CancellationToken);

        TestConsole console = new();
        KernCommandContext CreateContext(IReadOnlyList<string> args, TestConsole targetConsole) =>
            new(app, args, targetConsole, [], TimeProvider.System, options);

        int listExit = await new PermissionsListCommand().ExecuteAsync(CreateContext([], console), TestContext.Current.CancellationToken);
        Assert.Equal(0, listExit);
        Assert.Contains("tasks.read", console.Output, StringComparison.Ordinal);

        int rolesExit = await new PermissionsRolesCommand().ExecuteAsync(CreateContext([], console), TestContext.Current.CancellationToken);
        Assert.Equal(0, rolesExit);
        Assert.Contains("Member", console.Output, StringComparison.Ordinal);

        // Grant to role
        int grantRoleExit = await new PermissionsGrantCommand().ExecuteAsync(
            CreateContext(["--role", "Member", "tasks.write"], console),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, grantRoleExit);

        // Grant to user — never echoes raw user ID
        TestConsole userConsole = new();
        int grantUserExit = await new PermissionsGrantCommand().ExecuteAsync(
            CreateContext(["--user", "pii-user-999", "tasks.write"], userConsole),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, grantUserExit);
        Assert.DoesNotContain("pii-user-999", userConsole.Output, StringComparison.Ordinal);

        // Explicit --deny on user
        int denyUserExit = await new PermissionsRevokeCommand().ExecuteAsync(
            CreateContext(["--user", "pii-user-999", "--deny", "tasks.write"], userConsole),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, denyUserExit);
        Assert.DoesNotContain("pii-user-999", userConsole.Output, StringComparison.Ordinal);
        Assert.False(await evaluator.HasAsync(CreatePrincipal("pii-user-999"), _tasksWrite, TestContext.Current.CancellationToken));

        // Bad CLI arguments fail loudly
        Assert.Equal(1, await new PermissionsGrantCommand().ExecuteAsync(
            CreateContext(["--role", "Member", "undeclared.perm"], console),
            TestContext.Current.CancellationToken));
        Assert.Equal(1, await new PermissionsGrantCommand().ExecuteAsync(
            CreateContext(["--role", "Member", "--user", "u1", "tasks.read"], console),
            TestContext.Current.CancellationToken));
        Assert.Equal(1, await new PermissionsRevokeCommand().ExecuteAsync(
            CreateContext(["--role", "Member", "--deny", "tasks.read"], console),
            TestContext.Current.CancellationToken));
        Assert.Equal(1, await new PermissionsListCommand().ExecuteAsync(
            CreateContext(["--unknown"], console),
            TestContext.Current.CancellationToken));
    }

    private static ClaimsPrincipal CreatePrincipal(string userId, string? apiTokenId = null, IEnumerable<string>? scopes = null)
    {
        List<Claim> claims = [new(ClaimTypes.NameIdentifier, userId)];
        if (apiTokenId is not null)
        {
            claims.Add(new Claim(KernPermissionsConstants.ApiTokenIdClaimType, apiTokenId));
        }

        if (scopes is not null)
        {
            foreach (string scope in scopes)
            {
                claims.Add(new Claim(KernPermissionsConstants.ApiTokenScopeClaimType, scope));
            }
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private sealed class HeaderTestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestHeader";
        public const string UserHeader = "X-Test-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserHeader, out Microsoft.Extensions.Primitives.StringValues values)
                || string.IsNullOrWhiteSpace(values.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, values.ToString())], SchemeName);
            AuthenticationTicket ticket = new(new ClaimsPrincipal(identity), SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
