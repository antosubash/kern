using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Kern.Admin;
using Kern.Core;
using Kern.Core.Maintenance;
using Kern.Core.Maintenance.Commands;
using Kern.Core.UI;
using Kern.Data.Maintenance;
using Kern.Jobs;
using Kern.Jobs.Worker;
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

public sealed class MaintenanceTests
{
    private const string _validSecret = "kern-maint-bypass-secret-2026";
    private const string _rotatedSecret = "kern-maint-bypass-rotated-2026";

    [Fact]
    public void Validation_RejectsInvalidOptionsAndInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KernMaintenanceValidation.ValidateOptions(new KernMaintenanceOptions { CacheTtl = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KernMaintenanceValidation.ValidateOptions(new KernMaintenanceOptions { CacheTtl = TimeSpan.FromMinutes(10) }));
        Assert.Throws<ArgumentException>(() =>
            KernMaintenanceValidation.ValidateOptions(new KernMaintenanceOptions { BypassCookieName = "bad;cookie" }));
        Assert.Throws<ArgumentException>(() =>
            KernMaintenanceValidation.ValidateOptions(new KernMaintenanceOptions { BypassHeaderName = " " }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KernMaintenanceValidation.ValidateOptions(new KernMaintenanceOptions { DefaultRetryAfterSeconds = 0 }));
        Assert.Throws<ArgumentException>(() =>
            KernMaintenanceValidation.ValidateOptions(new KernMaintenanceOptions { DefaultMessage = "   " }));
        Assert.Throws<ArgumentException>(() =>
            KernMaintenanceValidation.ValidateOptions(new KernMaintenanceOptions { BypassAuthorizationPolicy = "   " }));
        Assert.Throws<ArgumentException>(() =>
            KernMaintenanceValidation.ValidateOptions(new KernMaintenanceOptions { ApiPrefix = "api" }));

        KernMaintenanceOptions badExcluded = new();
        badExcluded.ExcludedPaths.Add("no-leading-slash");
        Assert.Throws<ArgumentException>(() => KernMaintenanceValidation.ValidateOptions(badExcluded));

        Assert.Throws<ArgumentOutOfRangeException>(() => KernMaintenanceValidation.ValidateBypassSecret("short"));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernMaintenanceValidation.ValidateBypassSecret(new string('a', 257)));
        Assert.Throws<ArgumentException>(() => KernMaintenanceValidation.ValidateBypassSecret("secret-with-newline\nvalue"));
    }

    [Fact]
    public async Task Service_CachesStateUntilTtlExpires_AndInvalidatesOnMutations()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        CountingMaintenanceStore store = new(new InMemoryMaintenanceStore(clock));
        KernMaintenanceOptions options = new() { CacheTtl = TimeSpan.FromSeconds(5) };
        using KernMaintenanceService service = new(store, options, clock);

        MaintenanceState first = await service.GetStateAsync(ct);
        Assert.False(first.IsEnabled);
        Assert.Equal(1, store.GetCount);

        // Within TTL, subsequent reads hit the local cache with zero store calls.
        clock.Advance(TimeSpan.FromSeconds(4));
        MaintenanceState cached = await service.GetStateAsync(ct);
        Assert.False(cached.IsEnabled);
        Assert.Equal(1, store.GetCount);

        // Past TTL, store is queried again.
        clock.Advance(TimeSpan.FromSeconds(2));
        _ = await service.GetStateAsync(ct);
        Assert.Equal(2, store.GetCount);

        // Enable immediately updates local cache without another store GetStateAsync.
        MaintenanceState enabled = await service.EnableAsync(new MaintenanceEnableRequest(90, "Planned work"), ct);
        Assert.True(enabled.IsEnabled);
        MaintenanceState afterEnable = await service.GetStateAsync(ct);
        Assert.True(afterEnable.IsEnabled);
        Assert.Equal(2, store.GetCount);

        // Disable immediately updates local cache.
        _ = await service.DisableAsync(ct);
        MaintenanceState afterDisable = await service.GetStateAsync(ct);
        Assert.False(afterDisable.IsEnabled);
        Assert.Equal(2, store.GetCount);
    }

    [Fact]
    public async Task Middleware_Returns503ForWebApiAndInertia_WhileAllowingProbesAndExcludedPaths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplication app = CreateMaintenanceWebApp(options =>
        {
            options.ExcludedPaths.Add("/status");
        });
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        // Inactive fast path passes everything through.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/", UriKind.Relative), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/api/ping", UriKind.Relative), ct)).StatusCode);

        IKernMaintenanceService maintenance = app.Services.GetRequiredService<IKernMaintenanceService>();
        await maintenance.EnableAsync(
            new MaintenanceEnableRequest(
                RetryAfterSeconds: 120,
                Message: "Scheduled <script>alert(1)</script> upgrade"),
            ct);

        // Health, readiness, stylesheet, and excluded paths always pass.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/up", UriKind.Relative), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/ready", UriKind.Relative), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/status/live", UriKind.Relative), ct)).StatusCode);

        // Browser web request receives zero-JS HTML 503 with HTML-encoded message and Retry-After.
        HttpResponseMessage webResponse = await client.GetAsync(new Uri("/", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, webResponse.StatusCode);
        Assert.Equal("120", webResponse.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("no-store", webResponse.Headers.CacheControl?.ToString());
        Assert.Equal("text/html", webResponse.Content.Headers.ContentType?.MediaType);
        string html = await webResponse.Content.ReadAsStringAsync(ct);
        Assert.Contains(KernUiConventions.StylesheetPath, html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);

        // API request receives RFC 7807 problem+json.
        HttpResponseMessage apiResponse = await client.GetAsync(new Uri("/api/ping", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, apiResponse.StatusCode);
        Assert.Equal("application/problem+json", apiResponse.Content.Headers.ContentType?.MediaType);
        using JsonDocument apiJson = JsonDocument.Parse(await apiResponse.Content.ReadAsStringAsync(ct));
        Assert.Equal(503, apiJson.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(120, apiJson.RootElement.GetProperty("retryAfterSeconds").GetInt32());

        // Inertia request receives problem+json 503.
        using HttpRequestMessage inertiaReq = new(HttpMethod.Get, "/");
        inertiaReq.Headers.Add("X-Inertia", "true");
        HttpResponseMessage inertiaResponse = await client.SendAsync(inertiaReq, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, inertiaResponse.StatusCode);
        Assert.Equal("application/problem+json", inertiaResponse.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Middleware_SupportsSecretHeaderCookieBypass_AndRejectsTamperedOrRotatedCookies()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplication app = CreateMaintenanceWebApp();
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        IKernMaintenanceService maintenance = app.Services.GetRequiredService<IKernMaintenanceService>();
        await maintenance.EnableAsync(new MaintenanceEnableRequest(60, "Deploying", _validSecret), ct);

        // Wrong secret header is rejected with 503.
        using HttpRequestMessage wrongHeader = new(HttpMethod.Get, "/");
        wrongHeader.Headers.Add(KernMaintenanceOptions.DefaultBypassHeaderName, "wrong-secret-value-00000");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(wrongHeader, ct)).StatusCode);

        // Correct secret header succeeds and mints an HttpOnly bypass cookie.
        using HttpRequestMessage validHeader = new(HttpMethod.Get, "/");
        validHeader.Headers.Add(KernMaintenanceOptions.DefaultBypassHeaderName, _validSecret);
        HttpResponseMessage headerResponse = await client.SendAsync(validHeader, ct);
        Assert.Equal(HttpStatusCode.OK, headerResponse.StatusCode);
        Assert.True(headerResponse.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies));
        string cookieHeader = Assert.Single(setCookies);
        Assert.Contains(KernMaintenanceOptions.DefaultBypassCookieName, cookieHeader, StringComparison.Ordinal);
        Assert.Contains("httponly", cookieHeader, StringComparison.OrdinalIgnoreCase);

        // Extract raw cookie pair and send without header -> succeeds.
        string cookiePair = cookieHeader.Split(';', 2)[0];
        using HttpRequestMessage withCookie = new(HttpMethod.Get, "/");
        withCookie.Headers.Add("Cookie", cookiePair);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(withCookie, ct)).StatusCode);

        // Tampered cookie is rejected with 503.
        using HttpRequestMessage tamperedCookie = new(HttpMethod.Get, "/");
        tamperedCookie.Headers.Add("Cookie", $"{KernMaintenanceOptions.DefaultBypassCookieName}=tampered-ciphertext");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(tamperedCookie, ct)).StatusCode);

        // Rotating the secret invalidates the previously minted cookie.
        await maintenance.EnableAsync(new MaintenanceEnableRequest(60, "Rotated", _rotatedSecret), ct);
        using HttpRequestMessage staleCookie = new(HttpMethod.Get, "/");
        staleCookie.Headers.Add("Cookie", cookiePair);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(staleCookie, ct)).StatusCode);
    }

    [Fact]
    public async Task Middleware_AllowsBypassAuthorizationPolicy_AndBlocksUnauthorizedUsers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplication app = CreateMaintenanceWebApp(options =>
        {
            options.BypassAuthorizationPolicy = "KernAdmin";
        });
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        IKernMaintenanceService maintenance = app.Services.GetRequiredService<IKernMaintenanceService>();
        await maintenance.EnableAsync(new MaintenanceEnableRequest(60, "Admin check"), ct);

        // Anonymous -> 503.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(new Uri("/", UriKind.Relative), ct)).StatusCode);

        // Authenticated non-admin -> 503.
        using HttpRequestMessage userReq = new(HttpMethod.Get, "/");
        userReq.Headers.Add("X-Test-Role", "Member");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(userReq, ct)).StatusCode);

        // Authenticated Admin -> 200.
        using HttpRequestMessage adminReq = new(HttpMethod.Get, "/");
        adminReq.Headers.Add("X-Test-Role", "Admin");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(adminReq, ct)).StatusCode);
    }

    [Fact]
    public async Task QueueWorker_RunsByDefaultDuringMaintenance_AndPausesOnlyWhenPauseWorkersIsSet()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CounterBox counter = new();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureServices = services => services.AddSingleton(counter),
        };
        options.Packages.Add(new KernMaintenancePackage(static m => m.CacheTtl = TimeSpan.Zero));
        options.Packages.Add(new KernJobsPackage(static jobs =>
        {
            jobs.EnableEmbeddedWorker = false;
            jobs.RegisterJob<CountingJob, CountingJobHandler>(name: "maintenance.counting-job");
        }));

        await using WebApplication app = KernApp.Build([], options);
        IKernMaintenanceService maintenance = app.Services.GetRequiredService<IKernMaintenanceService>();
        IKernQueue queue = app.Services.GetRequiredService<IKernQueue>();
        KernQueueWorker worker = app.Services.GetRequiredService<KernQueueWorker>();

        // 1. Maintenance enabled WITHOUT PauseQueueWorkers -> worker still processes jobs.
        await maintenance.EnableAsync(new MaintenanceEnableRequest(60, "Web only", PauseQueueWorkers: false), ct);
        await queue.DispatchAsync(new CountingJob("job-1"), cancellationToken: ct);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(1, counter.Count);

        // 2. Maintenance enabled WITH PauseQueueWorkers -> worker pauses new claims.
        await maintenance.EnableAsync(new MaintenanceEnableRequest(60, "Full pause", PauseQueueWorkers: true), ct);
        await queue.DispatchAsync(new CountingJob("job-2"), cancellationToken: ct);
        Assert.Equal(0, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(1, counter.Count);

        // 3. Maintenance disabled -> queued job is claimed and executed.
        await maintenance.DisableAsync(ct);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(2, counter.Count);
    }

    [Fact]
    public async Task AdminDashboard_DisplaysRedactedMaintenanceBanner_WithoutSecretOrHash()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new TestAuthPackage());
        options.Packages.Add(new KernUiPackage());
        options.Packages.Add(new KernMaintenancePackage(static m =>
        {
            m.CacheTtl = TimeSpan.Zero;
            m.BypassAuthorizationPolicy = "KernAdmin";
        }));
        options.Packages.Add(new KernAdminPackage(static admin => admin.AuthorizationPolicy = "KernAdmin"));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        IKernMaintenanceService maintenance = app.Services.GetRequiredService<IKernMaintenanceService>();
        MaintenanceState state = await maintenance.EnableAsync(
            new MaintenanceEnableRequest(90, "Admin banner check", _validSecret, PauseQueueWorkers: true),
            ct);

        using HttpRequestMessage htmlReq = new(HttpMethod.Get, "/_kern/admin");
        htmlReq.Headers.Add("X-Test-Role", "Admin");
        HttpResponseMessage htmlResp = await client.SendAsync(htmlReq, ct);
        Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
        string html = await htmlResp.Content.ReadAsStringAsync(ct);
        Assert.Contains("Maintenance mode active", html, StringComparison.Ordinal);
        Assert.Contains("paused", html, StringComparison.Ordinal);
        Assert.DoesNotContain(_validSecret, html, StringComparison.Ordinal);
        Assert.DoesNotContain(state.BypassSecretHash!, html, StringComparison.Ordinal);

        using HttpRequestMessage jsonReq = new(HttpMethod.Get, "/_kern/admin/api/snapshot");
        jsonReq.Headers.Add("X-Test-Role", "Admin");
        HttpResponseMessage jsonResp = await client.SendAsync(jsonReq, ct);
        Assert.Equal(HttpStatusCode.OK, jsonResp.StatusCode);
        string json = await jsonResp.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain(_validSecret, json, StringComparison.Ordinal);
        Assert.DoesNotContain(state.BypassSecretHash!, json, StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement maintEl = doc.RootElement.GetProperty("maintenance");
        Assert.True(maintEl.GetProperty("available").GetBoolean());
        Assert.True(maintEl.GetProperty("isEnabled").GetBoolean());
        Assert.True(maintEl.GetProperty("pauseQueueWorkers").GetBoolean());
        Assert.Equal(90, maintEl.GetProperty("retryAfterSeconds").GetInt32());
    }

    [Fact]
    public async Task CliCommands_AppDownAndAppUp_ValidateFlagsEnforceSecretStdinAndToggleState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new() { EnableStaticAssets = false };
        options.Packages.Add(new KernMaintenancePackage(static m => m.CacheTtl = TimeSpan.Zero));

        await using WebApplication app = KernApp.Build([], options);
        IKernMaintenanceService maintenance = app.Services.GetRequiredService<IKernMaintenanceService>();
        TimeProvider clock = app.Services.GetRequiredService<TimeProvider>();

        // Reject --secret on command line (Rule 14).
        TestConsole rejectSecretConsole = new();
        int secretArgExit = await new AppDownCommand().ExecuteAsync(
            new KernCommandContext(app, ["--secret", _validSecret], rejectSecretConsole, [], clock, options),
            ct);
        Assert.Equal(1, secretArgExit);
        Assert.Contains("--secret-stdin", rejectSecretConsole.Output, StringComparison.Ordinal);

        // Reject unknown flags.
        TestConsole unknownFlagConsole = new();
        int unknownExit = await new AppDownCommand().ExecuteAsync(
            new KernCommandContext(app, ["--bogus"], unknownFlagConsole, [], clock, options),
            ct);
        Assert.Equal(1, unknownExit);

        // Enable with --retry, --message, --pause-workers, and --secret-stdin.
        TestConsole downConsole = new();
        using StringReader secretReader = new($"{_validSecret}\n");
        int downExit = await new AppDownCommand(secretReader).ExecuteAsync(
            new KernCommandContext(
                app,
                ["--retry", "180", "--message", "Rolling upgrade", "--pause-workers", "--secret-stdin"],
                downConsole,
                [],
                clock,
                options),
            ct);
        Assert.Equal(0, downExit);
        Assert.DoesNotContain(_validSecret, downConsole.Output, StringComparison.Ordinal);

        MaintenanceState state = await maintenance.GetStateAsync(ct);
        Assert.True(state.IsEnabled);
        Assert.Equal(180, state.RetryAfterSeconds);
        Assert.Equal("Rolling upgrade", state.Message);
        Assert.True(state.PauseQueueWorkers);
        Assert.NotNull(state.BypassSecretHash);
        Assert.True(KernMaintenanceValidation.VerifySecret(_validSecret, state.BypassSecretHash));
        Assert.DoesNotContain(state.BypassSecretHash, downConsole.Output, StringComparison.Ordinal);

        // Reject unexpected args on app:up.
        TestConsole badUpConsole = new();
        Assert.Equal(1, await new AppUpCommand().ExecuteAsync(
            new KernCommandContext(app, ["--extra"], badUpConsole, [], clock, options),
            ct));

        // Disable via app:up.
        TestConsole upConsole = new();
        Assert.Equal(0, await new AppUpCommand().ExecuteAsync(
            new KernCommandContext(app, [], upConsole, [], clock, options),
            ct));
        Assert.False((await maintenance.GetStateAsync(ct)).IsEnabled);
    }

    private static WebApplication CreateMaintenanceWebApp(Action<KernMaintenanceOptions>? configure = null)
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };

        options.Packages.Add(new TestAuthPackage());
        options.Packages.Add(new KernMaintenancePackage(m =>
        {
            m.CacheTtl = TimeSpan.Zero;
            configure?.Invoke(m);
        }));

        options.Routes.Web = static web =>
        {
            web.MapGet("/", static () => Results.Text("ok"));
            web.MapGet("/status/live", static () => Results.Text("status-ok"));
        };
        options.Routes.Api = static api =>
        {
            api.MapGet("/ping", static () => Results.Ok(new { pong = true }));
        };

        return KernApp.Build([], options);
    }

    private sealed class TestAuthPackage : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            app.ConfigureServices(static services =>
            {
                services.AddAuthentication("Test")
                    .AddScheme<AuthenticationSchemeOptions, TestRoleAuthHandler>("Test", static _ => { });
                services.AddAuthorizationBuilder()
                    .AddPolicy("KernAdmin", static p => p.RequireRole("Admin"));
            });
            app.ConfigureMiddleware(static webApp =>
            {
                webApp.UseAuthentication();
                webApp.UseAuthorization();
            });
        }
    }

    private sealed class CountingMaintenanceStore(IMaintenanceStore inner) : IMaintenanceStore
    {
        public int GetCount { get; private set; }

        public string DriverName => inner.DriverName;

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) =>
            inner.EnsureSchemaAsync(cancellationToken);

        public Task<MaintenanceState> GetStateAsync(CancellationToken cancellationToken = default)
        {
            GetCount++;
            return inner.GetStateAsync(cancellationToken);
        }

        public Task<MaintenanceState> EnableAsync(
            int retryAfterSeconds,
            string? message,
            string? bypassSecretHash,
            bool pauseQueueWorkers,
            CancellationToken cancellationToken = default) =>
            inner.EnableAsync(retryAfterSeconds, message, bypassSecretHash, pauseQueueWorkers, cancellationToken);

        public Task<MaintenanceState> DisableAsync(CancellationToken cancellationToken = default) =>
            inner.DisableAsync(cancellationToken);
    }

    private sealed class CounterBox
    {
        public int Count { get; set; }
    }

    private sealed record CountingJob(string Label) : IKernJob;

    private sealed class CountingJobHandler(CounterBox box) : IKernJobHandler<CountingJob>
    {
        public Task HandleAsync(CountingJob job, CancellationToken cancellationToken)
        {
            box.Count++;
            return Task.CompletedTask;
        }
    }

    private sealed class TestRoleAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Role", out var roleValues)
                || string.IsNullOrWhiteSpace(roleValues.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            Claim[] claims =
            [
                new(ClaimTypes.NameIdentifier, "test-user"),
                new(ClaimTypes.Role, roleValues.ToString()),
            ];
            ClaimsIdentity identity = new(claims, "Test");
            AuthenticationTicket ticket = new(new ClaimsPrincipal(identity), "Test");
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
