using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Claims;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Core.Features;
using Kern.Data.Features;
using Kern.Data.Testing;
using Kern.Inertia;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.FeatureManagement;
using Microsoft.FeatureManagement.FeatureFilters;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class FeatureFlagsTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Filters_EvaluateAlwaysOnDisabledUserRoleAndPercentage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKernFeatureFlags(options =>
        {
            options.DeclareFlag("always.on", defaultEnabled: true, defaultPercentage: 100);
            options.DeclareFlag("always.off", defaultEnabled: false);
            options.DeclareFlag("target.flag", defaultEnabled: false);
            options.DeclareFlag("pct.fifty", defaultEnabled: true, defaultPercentage: 50);
            options.DeclareFlag("pct.zero", defaultEnabled: true, defaultPercentage: 0);
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IFeatureManager manager = sp.GetRequiredService<IFeatureManager>();
        IFeatureFlagStore store = sp.GetRequiredService<IFeatureFlagStore>();
        KernFeatureDefinitionProvider provider = sp.GetRequiredService<KernFeatureDefinitionProvider>();

        Assert.True(await manager.IsEnabledAsync("always.on"));
        Assert.False(await manager.IsEnabledAsync("always.off"));
        Assert.False(await manager.IsEnabledAsync("pct.zero"));
        Assert.False(await manager.IsEnabledAsync("undeclared.flag"));

        // Per-user and per-role targeting via TargetingFilter & ContextualTargetingFilter
        await store.SetAsync(
            new FeatureFlagDefinition("target.flag", true, 0, ["user-42"], ["Beta"], null, _fixedNow),
            ct);
        await provider.InvalidateAsync("target.flag", ct);

        Assert.True(await manager.IsEnabledAsync("target.flag", new TargetingContext { UserId = "user-42", Groups = [] }));
        Assert.True(await manager.IsEnabledAsync("target.flag", new TargetingContext { UserId = "user-99", Groups = ["Beta"] }));
        Assert.False(await manager.IsEnabledAsync("target.flag", new TargetingContext { UserId = "user-99", Groups = ["Member"] }));

        // Verify HttpContext-backed KernTargetingContextAccessor uses opaque NameIdentifier and roles
        IHttpContextAccessor accessor = sp.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = CreateAuthenticatedContext("user-42", "alice@example.com", "Member");
        Assert.True(await manager.IsEnabledAsync("target.flag"));

        accessor.HttpContext = CreateAuthenticatedContext("user-99", "user-42", "Member");
        Assert.False(await manager.IsEnabledAsync("target.flag"));

        accessor.HttpContext = CreateAuthenticatedContext("user-99", "bob@example.com", "Beta");
        Assert.True(await manager.IsEnabledAsync("target.flag"));

        // PercentageFilter produces both true and false outcomes at 50% rollout
        bool sawTrue = false;
        bool sawFalse = false;
        for (int i = 0; i < 100 && (!sawTrue || !sawFalse); i++)
        {
            bool enabled = await manager.IsEnabledAsync("pct.fifty");
            sawTrue |= enabled;
            sawFalse |= !enabled;
        }

        Assert.True(sawTrue && sawFalse, "Expected 50% PercentageFilter to yield both true and false outcomes.");
    }

    [Theory]
    [InlineData("in-memory")]
    [InlineData("postgres")]
    public async Task TwoNodes_PropagateChangesAfterInvalidationAndTtlExpiry(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        await using KernPostgresTestDatabase? database = string.Equals(driver, "postgres", StringComparison.Ordinal)
            ? await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct)
            : null;
        InMemoryFeatureFlagStore? sharedMemory = database is null ? new InMemoryFeatureFlagStore(clock) : null;

        await using ServiceProvider nodeA = BuildNode(clock, database?.ConnectionString, sharedMemory, TimeSpan.FromSeconds(10));
        await using ServiceProvider nodeB = BuildNode(clock, database?.ConnectionString, sharedMemory, TimeSpan.FromSeconds(10));

        IFeatureManager managerA = nodeA.GetRequiredService<IFeatureManager>();
        IFeatureManager managerB = nodeB.GetRequiredService<IFeatureManager>();
        IFeatureFlagStore storeA = nodeA.GetRequiredService<IFeatureFlagStore>();
        KernFeatureDefinitionProvider providerA = nodeA.GetRequiredService<KernFeatureDefinitionProvider>();
        KernFeatureDefinitionProvider providerB = nodeB.GetRequiredService<KernFeatureDefinitionProvider>();

        // Warm both nodes' caches with disabled default
        Assert.False(await managerA.IsEnabledAsync("rollout.banner"));
        Assert.False(await managerB.IsEnabledAsync("rollout.banner"));

        // Node A enables flag and invalidates local cache
        await storeA.SetAsync(new FeatureFlagDefinition("rollout.banner", true, 100, [], [], null, _fixedNow), ct);
        await providerA.InvalidateAsync("rollout.banner", ct);

        Assert.True(await managerA.IsEnabledAsync("rollout.banner"));
        // Node B still holds cached false before TTL expiry
        Assert.False(await managerB.IsEnabledAsync("rollout.banner"));

        // Advance FakeTimeProvider past TTL -> Node B must see true without manual invalidation.
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.True(await managerB.IsEnabledAsync("rollout.banner"));

        // Disable on Node A and confirm immediate propagation when Node B invalidates
        await storeA.SetAsync(new FeatureFlagDefinition("rollout.banner", false, 0, [], [], null, clock.GetUtcNow()), ct);
        await providerA.InvalidateAsync("rollout.banner", ct);
        await providerB.InvalidateAsync("rollout.banner", ct);

        Assert.False(await managerA.IsEnabledAsync("rollout.banner"));
        Assert.False(await managerB.IsEnabledAsync("rollout.banner"));
    }

    [Fact]
    public void StartupValidation_ReportsAllFeatureFlagErrorsAtOnce()
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernFeatureFlagsPackage(static features =>
        {
            features.CacheTtl = TimeSpan.Zero;
            features.DeclareFlag("InvalidFlag");
            features.DeclareFlag("valid.flag", defaultPercentage: 150);
            features.DeclareFlag("valid.flag");
        }));

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.True(ex.Errors.Count >= 4, $"Expected at least 4 startup errors, got {ex.Errors.Count}: {string.Join("; ", ex.Errors)}");
        Assert.Contains(ex.Errors, static e => e.Contains("CacheTtl", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("InvalidFlag", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("defaultPercentage", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("declared more than once", StringComparison.Ordinal));
    }

    [Fact]
    public void StartupValidation_RejectsUndeclaredEndpointFeatureMetadata()
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernFeatureFlagsPackage(static features =>
        {
            features.DeclareFlag("known.flag");
        }));
        options.Routes.Api = static api =>
        {
            api.MapGet("/a", static () => "a").RequireFeature("unknown.one");
            api.MapGet("/b", static () => "b").RequireFeature("BadName");
            api.MapGet("/c", static () => "c").RequireFeature("known.flag");
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.Contains(ex.Errors, static e => e.Contains("unknown.one", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("BadName", StringComparison.Ordinal));
        Assert.DoesNotContain(ex.Errors, static e => e.Contains("known.flag", StringComparison.Ordinal));
    }

    [Fact]
    public void StartupValidation_RejectsRequireFeatureWhenPackageNotRegistered()
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Routes.Api = static api => api.MapGet("/gated", static () => "ok").RequireFeature("beta.api");

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.Contains(ex.Errors, static e => e.Contains("feature flags are not registered", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RequireFeatureEndpoint_Returns404WhenDisabledAnd200WhenEnabled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernFeatureFlagsPackage(static features =>
        {
            features.DeclareFlag("beta.api", defaultEnabled: false);
        }));
        options.Routes.Api = static api => api.MapGet("/beta", static () => "hello").RequireFeature("beta.api");

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage disabledResp = await client.GetAsync(new Uri("/api/beta", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.NotFound, disabledResp.StatusCode);

        IFeatureFlagStore store = app.Services.GetRequiredService<IFeatureFlagStore>();
        KernFeatureDefinitionProvider provider = app.Services.GetRequiredService<KernFeatureDefinitionProvider>();
        await store.SetAsync(new FeatureFlagDefinition("beta.api", true, 100, [], [], null, _fixedNow), ct);
        await provider.InvalidateAsync("beta.api", ct);

        using HttpResponseMessage enabledResp = await client.GetAsync(new Uri("/api/beta", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, enabledResp.StatusCode);
        Assert.Equal("hello", await enabledResp.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task CliCommands_EnableListDisableAndRejectBadInputsWithoutLeakingPii()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        TestConsole console = CreateWideConsole();
        InMemoryFeatureFlagStore sharedStore = new(clock);

        KernOptions options = CreateCliOptions(clock, console, sharedStore);
        Assert.Equal(0, await KernApp.RunAsync(["feature:enable", "tasks.beta", "--percentage", "40", "--role", "Beta", "--user", "secret-person@example.com"], options, ct));
        Assert.DoesNotContain("secret-person@example.com", console.Output, StringComparison.OrdinalIgnoreCase);

        console = CreateWideConsole();
        options = CreateCliOptions(clock, console, sharedStore);
        Assert.Equal(0, await KernApp.RunAsync(["feature:list"], options, ct));
        Assert.Contains("tasks.beta", console.Output, StringComparison.Ordinal);
        Assert.Contains("enabled", console.Output, StringComparison.Ordinal);
        Assert.Contains("40%", console.Output, StringComparison.Ordinal);
        Assert.Contains("Beta", console.Output, StringComparison.Ordinal);
        Assert.Contains("1 targeted", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-person@example.com", console.Output, StringComparison.OrdinalIgnoreCase);

        console = CreateWideConsole();
        options = CreateCliOptions(clock, console, sharedStore);
        Assert.Equal(0, await KernApp.RunAsync(["feature:disable", "tasks.beta"], options, ct));
        FeatureFlagDefinition? stored = await sharedStore.GetAsync("tasks.beta", ct);
        Assert.NotNull(stored);
        Assert.False(stored.Enabled);

        // Bad inputs (Rule 11 & Rule 20)
        string[][] badInvocations =
        [
            ["feature:list", "--unknown"],
            ["feature:enable"],
            ["feature:enable", ""],
            ["feature:enable", "undeclared.flag"],
            ["feature:enable", "tasks.beta", "--percentage", "-1"],
            ["feature:enable", "tasks.beta", "--percentage", "101"],
            ["feature:enable", "tasks.beta", "--percentage", "abc"],
            ["feature:enable", "tasks.beta", "--percentage"],
            ["feature:enable", "tasks.beta", "--percentage", "10", "--percentage", "20"],
            ["feature:enable", "tasks.beta", "--bogus"],
            ["feature:enable", "tasks.beta", "extra"],
            ["feature:disable"],
            ["feature:disable", "undeclared.flag"],
            ["feature:disable", "tasks.beta", "--bogus"],
        ];

        foreach (string[] invocation in badInvocations)
        {
            console = new TestConsole();
            options = CreateCliOptions(clock, console, sharedStore);
            Assert.Equal(1, await KernApp.RunAsync(invocation, options, ct));
        }
    }

    [Fact]
    public async Task InertiaShareFeatureFlags_ExposesEnabledFlagsAndRedactsTelemetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ConcurrentBag<string> recordedFlagTags = [];
        ConcurrentBag<string> recordedActivities = [];

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static s => string.Equals(s.Name, KernDiagnostics.FeaturesName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => recordedActivities.Add(activity.GetTagItem("kern.feature.name")?.ToString() ?? string.Empty),
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, KernDiagnostics.FeaturesName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (string.Equals(tag.Key, "kern.feature.name", StringComparison.Ordinal))
                {
                    recordedFlagTags.Add(tag.Value?.ToString() ?? string.Empty);
                }
            }
        });
        meterListener.Start();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernFeatureFlagsPackage(static features =>
        {
            features.DeclareFlag("alpha.on", defaultEnabled: true);
            features.DeclareFlag("beta.off", defaultEnabled: false);
        }));
        options.Packages.Add(new KernInertiaPackage());
        options.Register = static registrar => registrar.ShareFeatureFlags();
        options.Routes.Web = static web => web.MapGet("/test", static () => Kern.Inertia.Inertia.Render("TestPage"));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        using HttpRequestMessage request = new(HttpMethod.Get, new Uri("/test", UriKind.Relative));
        request.Headers.Add("X-Inertia", "true");
        using HttpResponseMessage response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("\"features\":[\"alpha.on\"]", json, StringComparison.Ordinal);
        Assert.DoesNotContain("beta.off", json, StringComparison.Ordinal);
        Assert.Contains("alpha.on", recordedActivities);
        Assert.Contains("beta.off", recordedFlagTags);
    }

    private static TestConsole CreateWideConsole()
    {
        TestConsole console = new();
        console.Profile.Width = 160;
        return console;
    }

    private static KernOptions CreateCliOptions(FakeTimeProvider clock, TestConsole console, IFeatureFlagStore store)
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            TimeProvider = clock,
            Console = console,
            ConfigureServices = services => services.AddSingleton(store),
        };
        options.Packages.Add(new KernFeatureFlagsPackage(static features =>
        {
            features.DeclareFlag("tasks.beta", description: "Beta tasks flag", defaultEnabled: false);
        }));
        return options;
    }

    private static ServiceProvider BuildNode(
        FakeTimeProvider clock,
        string? postgresConnectionString,
        InMemoryFeatureFlagStore? sharedMemory,
        TimeSpan cacheTtl)
    {
        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKernFeatureFlags(options =>
        {
            options.PostgresConnectionString = postgresConnectionString;
            options.CacheTtl = cacheTtl;
            options.DeclareFlag("rollout.banner", defaultEnabled: false);
        });

        if (sharedMemory is not null)
        {
            services.AddSingleton<IFeatureFlagStore>(sharedMemory);
        }

        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateAuthenticatedContext(string userId, string email, params string[] roles)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Email, email),
        ];
        claims.AddRange(roles.Select(static role => new Claim(ClaimTypes.Role, role)));

        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
        };
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
