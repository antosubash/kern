using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Data.Testing;
using Kern.RateLimiting;
using Kern.RateLimiting.Stores;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class RateLimitingHttpAndCliTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";
    private const string _secretPassword = "super-secret-ratelimit-pg-password-8812";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _listArgs = ["ratelimit:list"];
    private static readonly string[] _listLimitArgs = ["ratelimit:list", "--limit", "1"];
    private static readonly string[] _pruneArgs = ["ratelimit:prune"];
    private static readonly string[] _resetMissingArgs = ["ratelimit:reset", "missing:key"];
    private static readonly string[] _resetActiveArgs = ["ratelimit:reset", "api:user:42"];
    private static readonly string[] _listBadArgs = ["ratelimit:list", "--unexpected"];
    private static readonly string[] _listBadLimitArgs = ["ratelimit:list", "--limit", "0"];
    private static readonly string[] _pruneBadArgs = ["ratelimit:prune", "--unexpected"];
    private static readonly string[] _resetNoArgs = ["ratelimit:reset"];

    [Fact]
    public async Task EndpointPolicy_Returns429WithRetryAfterAndRedactedJson()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);

        KernOptions options = new()
        {
            AppName = "Kern RateLimit Endpoint Test",
            HealthPath = "/up",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services => services.AddSingleton<TimeProvider>(clock),
        };
        options.Packages.Add(new KernRateLimitingPackage(static limits =>
            limits.AddFixedWindow("strict", permitLimit: 2, window: TimeSpan.FromMinutes(1))));
        options.Routes.Api = static api =>
            api.MapGet("/limited", static () => Results.Ok(new { ok = true }))
                .RequireRateLimiting("strict");

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        Uri endpoint = new("/api/limited", UriKind.Relative);

        using HttpResponseMessage first = await client.GetAsync(endpoint, ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using HttpResponseMessage second = await client.GetAsync(endpoint, ct);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        using HttpResponseMessage rejected = await client.GetAsync(endpoint, ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);

        Assert.True(rejected.Headers.TryGetValues("Retry-After", out IEnumerable<string>? retryHeaders));
        string retryHeaderValue = Assert.Single(retryHeaders);
        Assert.True(int.TryParse(retryHeaderValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int retrySeconds));
        Assert.True(retrySeconds >= 1);

        string body = await rejected.Content.ReadAsStringAsync(ct);
        using JsonDocument doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.TryGetProperty("error", out JsonElement errorProp));
        Assert.False(string.IsNullOrWhiteSpace(errorProp.GetString()));
        Assert.True(doc.RootElement.TryGetProperty("retryAfterSeconds", out JsonElement retryProp));
        Assert.True(retryProp.GetInt32() >= 1);

        Assert.DoesNotContain("ip:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("user:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unknown", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MultiNodeRateLimiting_TwoNodesSharePostgresBudget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        await using WebApplication nodeA = BuildSharedNodeApp("Node A", database.ConnectionString);
        await using WebApplication nodeB = BuildSharedNodeApp("Node B", database.ConnectionString);

        await nodeA.StartAsync(ct);
        await nodeB.StartAsync(ct);

        using HttpClient clientA = nodeA.GetTestClient();
        using HttpClient clientB = nodeB.GetTestClient();
        Uri endpoint = new("/api/shared", UriKind.Relative);

        using (HttpResponseMessage r1 = await clientA.GetAsync(endpoint, ct))
        {
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        }

        using (HttpResponseMessage r2 = await clientA.GetAsync(endpoint, ct))
        {
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        }

        using (HttpResponseMessage r3 = await clientB.GetAsync(endpoint, ct))
        {
            Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
        }

        using (HttpResponseMessage r4 = await clientA.GetAsync(endpoint, ct))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, r4.StatusCode);
        }

        using (HttpResponseMessage r5 = await clientB.GetAsync(endpoint, ct))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, r5.StatusCode);
        }
    }

    [Fact]
    public async Task GlobalPolicy_SkipsHealthPathAndLimitsOtherRoutes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);

        KernOptions options = new()
        {
            AppName = "Kern RateLimit Global Test",
            HealthPath = "/up",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services => services.AddSingleton<TimeProvider>(clock),
        };
        options.Packages.Add(new KernRateLimitingPackage(static limits =>
        {
            limits.AddFixedWindow("global", permitLimit: 1, window: TimeSpan.FromMinutes(1));
            limits.GlobalPolicy = "global";
        }));
        options.Routes.Api = static api =>
            api.MapGet("/ping", static () => Results.Ok(new { ok = true }));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        Uri healthUri = new("/up", UriKind.Relative);
        Uri pingUri = new("/api/ping", UriKind.Relative);

        for (int i = 0; i < 3; i++)
        {
            using HttpResponseMessage healthResponse = await client.GetAsync(healthUri, ct);
            Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
        }

        using HttpResponseMessage firstPing = await client.GetAsync(pingUri, ct);
        Assert.Equal(HttpStatusCode.OK, firstPing.StatusCode);

        using HttpResponseMessage secondPing = await client.GetAsync(pingUri, ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, secondPing.StatusCode);
    }

    [Fact]
    public void Validator_RejectsInvalidOptionsAndAggregatesErrors()
    {
        KernRateLimitingOptions options = new()
        {
            GlobalPolicy = "missing-policy",
            PostgresConnectionString = $"Host=127.0.0.1;Password={_secretPassword};BadSyntaxWithoutEquals",
        };
        options.AddFixedWindow("", permitLimit: 0, window: TimeSpan.FromMilliseconds(500));
        options.AddFixedWindow("UPPER_BAD", permitLimit: 5, window: TimeSpan.FromMinutes(1));
        options.AddFixedWindow("dup", permitLimit: 5, window: TimeSpan.FromMinutes(1));
        options.AddFixedWindow("dup", permitLimit: 5, window: TimeSpan.FromMinutes(1));
        options.ExcludeGlobalPath("relative/path");
        options.ExcludeGlobalPath("/bad?query=1");

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernRateLimitingValidator.Validate(options));

        Assert.Contains(ex.Errors, static e => e.Contains("name must not be null, empty, or whitespace", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("UPPER_BAD", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("more than once", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("PermitLimit", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Window", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("GlobalPolicy", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("ExcludedPaths", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("PostgresConnectionString", StringComparison.Ordinal));
        Assert.DoesNotContain(_secretPassword, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ex.Errors, static e => e.Contains(_secretPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CliCommands_ListPruneAndResetWork()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryRateLimitStore sharedStore = new(clock);

        Assert.True((await sharedStore.TryAcquireFixedWindowAsync("api:user:42", 10, TimeSpan.FromMinutes(5), permitCount: 3, cancellationToken: ct)).Acquired);
        Assert.True((await sharedStore.TryAcquireFixedWindowAsync("api:user:99", 10, TimeSpan.FromMinutes(5), permitCount: 1, cancellationToken: ct)).Acquired);
        Assert.True((await sharedStore.TryAcquireFixedWindowAsync("old:user:7", 10, TimeSpan.FromSeconds(10), permitCount: 2, cancellationToken: ct)).Acquired);

        clock.Advance(TimeSpan.FromSeconds(20));

        KernOptions CreateOptions(TestConsole console) => new()
        {
            AppName = "Kern RateLimit CLI Test",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            Packages = { new KernRateLimitingPackage() },
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IRateLimitStore>(sharedStore);
            },
        };

        using (TestConsole listCheckConsole = CreateConsole())
        {
            IReadOnlyList<IKernCommand> commands = KernApp.GetAllCommands(CreateOptions(listCheckConsole));
            Assert.Contains(commands, static c => string.Equals(c.Name, "ratelimit:list", StringComparison.Ordinal));
            Assert.Contains(commands, static c => string.Equals(c.Name, "ratelimit:reset", StringComparison.Ordinal));
            Assert.Contains(commands, static c => string.Equals(c.Name, "ratelimit:prune", StringComparison.Ordinal));
        }

        using (TestConsole listConsole = CreateConsole())
        {
            Assert.Equal(0, await KernApp.RunAsync(_listArgs, CreateOptions(listConsole), ct));
            Assert.Contains("api:user:42", listConsole.Output, StringComparison.Ordinal);
            Assert.Contains("api:user:99", listConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("old:user:7", listConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole listLimitConsole = CreateConsole())
        {
            Assert.Equal(0, await KernApp.RunAsync(_listLimitArgs, CreateOptions(listLimitConsole), ct));
            Assert.Contains("api:user:42", listLimitConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("api:user:99", listLimitConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole pruneConsole = CreateConsole())
        {
            Assert.Equal(0, await KernApp.RunAsync(_pruneArgs, CreateOptions(pruneConsole), ct));
            Assert.Contains("Pruned 1 expired rate limit bucket.", pruneConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole resetMissingConsole = CreateConsole())
        {
            Assert.Equal(1, await KernApp.RunAsync(_resetMissingArgs, CreateOptions(resetMissingConsole), ct));
            Assert.DoesNotContain("missing:key", resetMissingConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole resetActiveConsole = CreateConsole())
        {
            Assert.Equal(0, await KernApp.RunAsync(_resetActiveArgs, CreateOptions(resetActiveConsole), ct));
            Assert.Contains("Rate limit partition reset.", resetActiveConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("api:user:42", resetActiveConsole.Output, StringComparison.Ordinal);
        }

        IReadOnlyList<RateLimitBucketSummary> remaining = await sharedStore.ListActiveAsync(cancellationToken: ct);
        Assert.Single(remaining);
        Assert.Equal("api:user:99", remaining[0].PartitionKey);

        string[][] badInvocations = [_listBadArgs, _listBadLimitArgs, _pruneBadArgs, _resetNoArgs];
        foreach (string[] badArgs in badInvocations)
        {
            using TestConsole badConsole = CreateConsole();
            Assert.Equal(1, await KernApp.RunAsync(badArgs, CreateOptions(badConsole), ct));
        }
    }

    [Fact]
    public async Task RateLimiter_TelemetryOmitsPartitionKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using TelemetryCapture capture = new(KernDiagnostics.RateLimitingName);

        const string sensitivePartitionKey = "user:secret-email@example.com";
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryRateLimitStore store = new(clock);
        using DistributedFixedWindowRateLimiter limiter = new(
            store,
            policyName: "auth",
            fullPartitionKey: sensitivePartitionKey,
            permitLimit: 1,
            window: TimeSpan.FromMinutes(1),
            timeProvider: clock);

        using (RateLimitLease acquiredLease = await limiter.AcquireAsync(1, ct))
        {
            Assert.True(acquiredLease.IsAcquired);
        }

        using (RateLimitLease rejectedLease = await limiter.AcquireAsync(1, ct))
        {
            Assert.False(rejectedLease.IsAcquired);
        }

        Activity[] activities = [.. capture.Activities];
        Assert.Contains(
            activities,
            static a =>
                string.Equals(a.OperationName, "kern.ratelimit.acquire", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.ratelimit.policy"), "auth", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.ratelimit.outcome"), "acquired", StringComparison.Ordinal));
        Assert.Contains(
            activities,
            static a =>
                string.Equals(a.OperationName, "kern.ratelimit.acquire", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.ratelimit.policy"), "auth", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.ratelimit.outcome"), "rejected", StringComparison.Ordinal));

        foreach (Activity activity in activities)
        {
            Assert.DoesNotContain("secret-email", activity.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("user:", activity.DisplayName, StringComparison.OrdinalIgnoreCase);
            AssertTagsExclude([.. activity.TagObjects], "secret-email", "user:");
        }

        CapturedMeasurement<long>[] measurements = [.. capture.LongMeasurements];
        Assert.Contains(
            measurements,
            static m =>
                string.Equals(m.InstrumentName, "kern.ratelimit.decisions", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.ratelimit.policy"), "auth", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.ratelimit.outcome"), "acquired", StringComparison.Ordinal));
        Assert.Contains(
            measurements,
            static m =>
                string.Equals(m.InstrumentName, "kern.ratelimit.decisions", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.ratelimit.policy"), "auth", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.ratelimit.outcome"), "rejected", StringComparison.Ordinal));

        foreach (CapturedMeasurement<long> measurement in measurements)
        {
            AssertTagsExclude(measurement.Tags, "secret-email", "user:");
        }
    }

    private static WebApplication BuildSharedNodeApp(string appName, string connectionString)
    {
        KernOptions options = new()
        {
            AppName = appName,
            HealthPath = "/up",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernRateLimitingPackage(limits =>
        {
            limits.PostgresConnectionString = connectionString;
            limits.AddFixedWindow("shared", permitLimit: 3, window: TimeSpan.FromMinutes(1));
        }));
        options.Routes.Api = static api =>
            api.MapGet("/shared", static () => Results.Ok(new { ok = true }))
                .RequireRateLimiting("shared");

        return KernApp.Build([], options);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(200);
        return console;
    }

    private static string? GetTagString(Activity activity, string key) =>
        GetTagString([.. activity.TagObjects], key);

    private static string? GetTagString(IReadOnlyList<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (string.Equals(tag.Key, key, StringComparison.Ordinal))
            {
                return Convert.ToString(tag.Value, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static void AssertTagsExclude(IReadOnlyList<KeyValuePair<string, object?>> tags, params string[] forbidden)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            string value = Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? string.Empty;
            foreach (string secret in forbidden)
            {
                Assert.DoesNotContain(secret, tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(secret, value, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private sealed record CapturedMeasurement<T>(string InstrumentName, T Value, KeyValuePair<string, object?>[] Tags);

    private sealed class TelemetryCapture : IDisposable
    {
        private readonly ActivityListener _activityListener;
        private readonly MeterListener _meterListener;

        public TelemetryCapture(string sourceAndMeterName)
        {
            _activityListener = new ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, sourceAndMeterName, StringComparison.Ordinal),
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Activities.Enqueue,
            };
            ActivitySource.AddActivityListener(_activityListener);

            _meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (string.Equals(instrument.Meter.Name, sourceAndMeterName, StringComparison.Ordinal))
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };
            _meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
                LongMeasurements.Enqueue(new CapturedMeasurement<long>(instrument.Name, measurement, tags.ToArray())));
            _meterListener.Start();
        }

        public ConcurrentQueue<Activity> Activities { get; } = new();

        public ConcurrentQueue<CapturedMeasurement<long>> LongMeasurements { get; } = new();

        public void Dispose()
        {
            _activityListener.Dispose();
            _meterListener.Dispose();
        }
    }
}
