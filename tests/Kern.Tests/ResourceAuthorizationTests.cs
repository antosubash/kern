using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Kern.Auth;
using Kern.Core;
using Kern.Core.Authorization;
using Kern.Playground.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class ResourceAuthorizationTests
{
    private static readonly System.Text.Json.JsonSerializerOptions _webJsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    [Fact]
    public void StartupValidation_ReportsAllUnregisteredEndpointAndRequiredPoliciesAtOnce()
    {
        KernOptions options = new()
        {
            AppName = "Missing Policy App",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
            ConfigureServices = static services =>
            {
                services.AddAuthorizationBuilder()
                    .AddPolicy("known.policy", static policy => policy.RequireAuthenticatedUser());
            },
        };

        options.Authorization.RequirePolicies("missing.required");
        options.Routes.Api = static api =>
        {
            api.MapGet("/ok", static () => Results.Ok()).RequireAuthorization("known.policy");
            api.MapGet("/first", static () => Results.Ok()).RequireAuthorization("missing.first");
            api.MapDelete("/second/{id:int}", static () => Results.NoContent()).RequireAuthorization("missing.second");
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.Equal(3, ex.Errors.Count);
        Assert.Contains(ex.Errors, static e => e.Contains("missing.first", StringComparison.Ordinal) && e.Contains("/api/first", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("missing.second", StringComparison.Ordinal) && e.Contains("/api/second/{id:int}", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("missing.required", StringComparison.Ordinal));
    }

    [Fact]
    public void StartupValidation_FailsWhenPolicyReferencedWithoutAuthorizationServices()
    {
        KernOptions options = new()
        {
            AppName = "No Auth App",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Routes.Api = static api =>
        {
            api.MapGet("/secret", static () => Results.Ok()).RequireAuthorization("tasks.edit");
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.Contains(ex.Errors, static e => e.Contains("tasks.edit", StringComparison.Ordinal) && e.Contains("not registered", StringComparison.Ordinal));
    }

    [Fact]
    public void StartupValidation_RejectsInvalidPolicyNamesAddedDirectlyToOptions()
    {
        KernOptions options = new()
        {
            AppName = "Invalid Policy Name App",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Authorization.RequiredPolicies.Add("   ");
        options.Authorization.RequiredPolicies.Add("bad\npolicy");
        options.Authorization.RequiredPolicies.Add(new string('p', KernAuthorizationValidation.MaxPolicyNameLength + 1));

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernStartupValidator.Validate(options));
        Assert.Equal(3, ex.Errors.Count);
    }

    [Fact]
    public void StartupValidation_AllowsCustomAuthorizationPolicyProvider()
    {
        KernOptions options = new()
        {
            AppName = "Custom Provider App",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
            ConfigureServices = static services =>
            {
                services.AddAuthorization();
                services.AddSingleton<IAuthorizationPolicyProvider, DynamicTestPolicyProvider>();
            },
        };
        options.Routes.Api = static api =>
        {
            api.MapGet("/dynamic", static () => Results.Ok()).RequireAuthorization("dynamic:perm");
        };

        WebApplication app = KernApp.Build([], options);
        Assert.NotNull(app);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("bad\tname")]
    public void BadPolicyNames_AreRejectedEagerly(string? policyName)
    {
        ServiceCollection services = new();
        Assert.Throws<ArgumentException>(() =>
            services.AddKernResourcePolicy<SampleDoc>(policyName!, static (_, _) => true));

        KernAuthorizationOptions authOptions = new();
        Assert.Throws<ArgumentException>(() => authOptions.RequirePolicies(policyName!));
    }

    [Fact]
    public void TooLongPolicyName_AndNullDelegate_AreRejected()
    {
        ServiceCollection services = new();
        string tooLong = new('x', KernAuthorizationValidation.MaxPolicyNameLength + 1);
        Assert.Throws<ArgumentException>(() =>
            services.AddKernResourcePolicy<SampleDoc>(tooLong, static (_, _) => true));
        Assert.Throws<ArgumentNullException>(() =>
            services.AddKernResourcePolicy<SampleDoc>("doc.edit", null!));
    }

    [Fact]
    public async Task InlineResourcePolicy_EnforcesOwnerAdminAndFailClosedNullResource()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddKernResourcePolicy<SampleDoc>(
            "doc.edit",
            static (ctx, doc) => ctx.User.IsInRole("Admin")
                || string.Equals(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), doc.OwnerId, StringComparison.Ordinal));
        services.AddKernResourcePolicy<SampleDoc>(
            "doc.delete",
            static (ctx, doc) => string.Equals(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), doc.OwnerId, StringComparison.Ordinal));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IAuthorizationService auth = provider.GetRequiredService<IAuthorizationService>();
        SampleDoc ownedDoc = new("u1");

        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        ClaimsPrincipal owner = CreateUser("u1", "Member");
        ClaimsPrincipal other = CreateUser("u2", "Member");
        ClaimsPrincipal admin = CreateUser("u-admin", "Admin");

        Assert.False((await auth.AuthorizeAsync(anonymous, ownedDoc, "doc.edit")).Succeeded);
        Assert.True((await auth.AuthorizeAsync(owner, ownedDoc, "doc.edit")).Succeeded);
        Assert.False((await auth.AuthorizeAsync(other, ownedDoc, "doc.edit")).Succeeded);
        Assert.True((await auth.AuthorizeAsync(admin, ownedDoc, "doc.edit")).Succeeded);

        // Policy distinction: doc.delete does not grant Admin override.
        Assert.True((await auth.AuthorizeAsync(owner, ownedDoc, "doc.delete")).Succeeded);
        Assert.False((await auth.AuthorizeAsync(admin, ownedDoc, "doc.delete")).Succeeded);

        // Null resource must fail closed even for Admin.
        Assert.False((await auth.AuthorizeAsync(admin, resource: null, "doc.edit")).Succeeded);
    }

    [Fact]
    public async Task PlaygroundTasks_EnforceOwnerOnlyEditAndDelete_WithoutLeakingOwnerIdOrPolicyNames()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();

        using HttpClient anonClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using HttpClient memberClient = await SignInAsync(factory, "demo@kern.dev", ct);
        using HttpClient adminClient = await SignInAsync(factory, "admin@kern.dev", ct);

        // Create a task owned by demo-user.
        using HttpResponseMessage createResponse = await memberClient.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Member owned task", notes = "secret notes" },
            ct);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        string createdRaw = await createResponse.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("ownerId", createdRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("demo-user", createdRaw, StringComparison.Ordinal);

        TaskItem? created = System.Text.Json.JsonSerializer.Deserialize<TaskItem>(
            createdRaw,
            _webJsonOptions);
        Assert.NotNull(created);

        // Create an unowned task anonymously.
        using HttpResponseMessage unownedCreate = await anonClient.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Unowned task" },
            ct);
        Assert.Equal(HttpStatusCode.Created, unownedCreate.StatusCode);
        TaskItem? unowned = await unownedCreate.Content.ReadFromJsonAsync<TaskItem>(ct);
        Assert.NotNull(unowned);

        // Anonymous PATCH and DELETE fail closed with 401.
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.PatchAsJsonAsync($"/api/tasks/{created.Id}", new { done = true }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.DeleteAsync(new Uri($"/api/tasks/{created.Id}", UriKind.Relative), ct)).StatusCode);

        // Non-owner (demo-user) cannot edit or delete admin-user's seeded task #2 or unowned task.
        using HttpResponseMessage forbidPatch = await memberClient.PatchAsJsonAsync($"/api/tasks/2", new { done = true }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidPatch.StatusCode);
        string forbidBody = await forbidPatch.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("tasks.edit", forbidBody, StringComparison.Ordinal);
        Assert.DoesNotContain("admin-user", forbidBody, StringComparison.Ordinal);

        using HttpResponseMessage forbidDelete = await memberClient.DeleteAsync(new Uri($"/api/tasks/{unowned.Id}", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidDelete.StatusCode);
        Assert.DoesNotContain("tasks.delete", await forbidDelete.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

        // Owner can edit and delete their own task.
        Assert.Equal(HttpStatusCode.OK, (await memberClient.PatchAsJsonAsync($"/api/tasks/{created.Id}", new { done = true }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await memberClient.DeleteAsync(new Uri($"/api/tasks/{created.Id}", UriKind.Relative), ct)).StatusCode);

        // Admin override can edit and delete unowned tasks.
        Assert.Equal(HttpStatusCode.OK, (await adminClient.PatchAsJsonAsync($"/api/tasks/{unowned.Id}", new { done = true }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await adminClient.DeleteAsync(new Uri($"/api/tasks/{unowned.Id}", UriKind.Relative), ct)).StatusCode);

        // Inertia /tasks JSON exposes redacted boolean capabilities, never ownerId or policy names.
        using HttpRequestMessage inertiaReq = new(HttpMethod.Get, new Uri("/tasks", UriKind.Relative));
        inertiaReq.Headers.TryAddWithoutValidation("X-Inertia", "true");
        using HttpResponseMessage inertiaRes = await memberClient.SendAsync(inertiaReq, ct);
        Assert.Equal(HttpStatusCode.OK, inertiaRes.StatusCode);
        string inertiaJson = await inertiaRes.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("ownerId", inertiaJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tasks.edit", inertiaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("tasks.delete", inertiaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("tasks.create", inertiaJson, StringComparison.Ordinal);
        Assert.Contains("\"can\":{\"create\":true}", inertiaJson, StringComparison.Ordinal);
        Assert.Contains("\"1\":{\"edit\":true,\"delete\":true}", inertiaJson, StringComparison.Ordinal);
        Assert.Contains("\"2\":{\"edit\":false,\"delete\":false}", inertiaJson, StringComparison.Ordinal);
    }

    private static async Task<HttpClient> SignInAsync(
        WebApplicationFactory<Program> factory,
        string email,
        CancellationToken ct)
    {
        HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = true,
            AllowAutoRedirect = false,
        });
        string? configuredSeed = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD");
        string password = string.IsNullOrWhiteSpace(configuredSeed) ? "kern-demo-pass" : configuredSeed;

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email, password },
            ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private static ClaimsPrincipal CreateUser(string id, string role) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Role, role)],
            KernAuthDefaults.AuthenticationScheme));

    private sealed record SampleDoc(string? OwnerId);

    private sealed class DynamicTestPolicyProvider : IAuthorizationPolicyProvider
    {
        public Task<AuthorizationPolicy> GetDefaultPolicyAsync() =>
            Task.FromResult(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() =>
            Task.FromResult<AuthorizationPolicy?>(null);

        public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName) =>
            Task.FromResult<AuthorizationPolicy?>(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
    }
}
