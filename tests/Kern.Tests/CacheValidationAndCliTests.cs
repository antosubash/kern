using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using Kern.Cache;
using Kern.Cache.Stores;
using Kern.Core;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class CacheValidationAndCliTests
{
    private const string _secretPassword = "super-secret-pg-password-9421";
    private const string _secretCacheKey = "secret-cache-key";
    private const string _secretCacheValue = "super-secret-value";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _statsArgs = ["cache:stats"];
    private static readonly string[] _pruneArgs = ["cache:prune"];
    private static readonly string[] _clearArgs = ["cache:clear"];
    private static readonly string[] _clearForceArgs = ["cache:clear", "--force"];
    private static readonly string[] _statsBadArgs = ["cache:stats", "--unexpected"];
    private static readonly string[] _pruneBadArgs = ["cache:prune", "--unexpected"];
    private static readonly string[] _clearBadArgs = ["cache:clear", "--unexpected"];
    private static readonly string[] _clearDuplicateForceArgs = ["cache:clear", "--force", "--force"];

    [Fact]
    public void Validator_RejectsInvalidOptionsAndAggregatesErrors()
    {
        KernCacheOptions invalid = new()
        {
            DefaultExpiration = TimeSpan.Zero,
            DefaultLocalCacheExpiration = TimeSpan.FromSeconds(5),
            MaximumPayloadBytes = 512,
            MaximumKeyLength = 8,
            KeyPrefix = "UPPER",
            PostgresConnectionString = $"Host=127.0.0.1;Password={_secretPassword};BadSyntaxWithoutEquals",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernCacheValidator.Validate(invalid));

        Assert.Contains(ex.Errors, static e => e.Contains("DefaultExpiration", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("MaximumPayloadBytes", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("MaximumKeyLength", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("KeyPrefix", StringComparison.Ordinal));
        Assert.Contains(
            ex.Errors,
            static e => e.Contains("PostgresConnectionString is not a valid Npgsql connection string", StringComparison.Ordinal));
        Assert.DoesNotContain(_secretPassword, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ex.Errors, static e => e.Contains(_secretPassword, StringComparison.Ordinal));

        KernCacheOptions secondInvalid = new()
        {
            DefaultExpiration = TimeSpan.FromSeconds(10),
            DefaultLocalCacheExpiration = TimeSpan.FromSeconds(20),
            MaximumPayloadBytes = 65L * 1024 * 1024,
            MaximumKeyLength = 2048,
            KeyPrefix = "has space",
            PostgresConnectionString = "   ",
        };

        KernStartupException secondEx = Assert.Throws<KernStartupException>(() => KernCacheValidator.Validate(secondInvalid));

        Assert.Contains(secondEx.Errors, static e => e.Contains("DefaultLocalCacheExpiration", StringComparison.Ordinal));
        Assert.Contains(secondEx.Errors, static e => e.Contains("MaximumPayloadBytes", StringComparison.Ordinal));
        Assert.Contains(secondEx.Errors, static e => e.Contains("MaximumKeyLength", StringComparison.Ordinal));
        Assert.Contains(secondEx.Errors, static e => e.Contains("KeyPrefix", StringComparison.Ordinal));
        Assert.Contains(secondEx.Errors, static e => e.Contains("PostgresConnectionString", StringComparison.Ordinal));

        KernCacheOptions negativeAndBlank = new()
        {
            DefaultExpiration = TimeSpan.FromSeconds(-1),
            DefaultLocalCacheExpiration = TimeSpan.Zero,
            KeyPrefix = "   ",
        };

        KernStartupException negativeEx = Assert.Throws<KernStartupException>(() => KernCacheValidator.Validate(negativeAndBlank));

        Assert.Contains(negativeEx.Errors, static e => e.Contains("DefaultExpiration", StringComparison.Ordinal));
        Assert.Contains(negativeEx.Errors, static e => e.Contains("DefaultLocalCacheExpiration", StringComparison.Ordinal));
        Assert.Contains(negativeEx.Errors, static e => e.Contains("KeyPrefix", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KernCachePackage_WiresHybridCacheDistributedCacheAndCommands()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        ServiceCollection diServices = new();
        bool configureHybridInvoked = false;
        diServices.AddKernCache(options =>
        {
            options.KeyPrefix = "pkg-test";
            options.ConfigureHybridCache = _ => configureHybridInvoked = true;
        });

        await using (ServiceProvider provider = diServices.BuildServiceProvider())
        {
            IKernCacheStore store = provider.GetRequiredService<IKernCacheStore>();
            IDistributedCache distributed = provider.GetRequiredService<IDistributedCache>();
            HybridCache hybrid = provider.GetRequiredService<HybridCache>();

            Assert.Same(store, distributed);
            Assert.NotNull(hybrid);
            Assert.True(configureHybridInvoked);
            Assert.Equal("memory", store.DriverName);
        }

        FakeTimeProvider clock = new(_fixedNow);
        KernCacheOptions storeOptions = new() { KeyPrefix = "cli-test" };
        InMemoryCacheStore sharedStore = new(storeOptions, clock);

        await sharedStore.SetAsync(
            "active-entry",
            Encoding.UTF8.GetBytes("active"),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) },
            ct);
        await sharedStore.SetAsync(
            "expired-entry",
            Encoding.UTF8.GetBytes("expired"),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) },
            ct);

        clock.Advance(TimeSpan.FromMinutes(2));

        KernOptions CreateOptions(TestConsole console) => new()
        {
            AppName = "Kern Cache Package Test",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            Packages =
            {
                new KernCachePackage(static cache => cache.KeyPrefix = "cli-test"),
            },
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IKernCacheStore>(sharedStore);
            },
        };

        using (TestConsole listConsole = CreateConsole())
        {
            IReadOnlyList<IKernCommand> commands = KernApp.GetAllCommands(CreateOptions(listConsole));
            Assert.Contains(commands, static c => string.Equals(c.Name, "cache:stats", StringComparison.Ordinal));
            Assert.Contains(commands, static c => string.Equals(c.Name, "cache:prune", StringComparison.Ordinal));
            Assert.Contains(commands, static c => string.Equals(c.Name, "cache:clear", StringComparison.Ordinal));
        }

        using (TestConsole statsConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(_statsArgs, CreateOptions(statsConsole), ct);
            Assert.Equal(0, exitCode);
            Assert.Contains("memory", statsConsole.Output, StringComparison.Ordinal);
            Assert.Contains("cli-test", statsConsole.Output, StringComparison.Ordinal);
            Assert.Contains("1", statsConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole pruneConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(_pruneArgs, CreateOptions(pruneConsole), ct);
            Assert.Equal(0, exitCode);
            Assert.Contains("Pruned 1 expired cache entry.", pruneConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole clearRefusedConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(_clearArgs, CreateOptions(clearRefusedConsole), ct);
            Assert.Equal(1, exitCode);
            Assert.Contains("--force", clearRefusedConsole.Output, StringComparison.Ordinal);
            Assert.Equal(1L, await sharedStore.CountActiveAsync(ct));
        }

        using (TestConsole clearForceConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(_clearForceArgs, CreateOptions(clearForceConsole), ct);
            Assert.Equal(0, exitCode);
            Assert.Contains("Cleared 1 cache entry.", clearForceConsole.Output, StringComparison.Ordinal);
            Assert.Equal(0L, await sharedStore.CountActiveAsync(ct));
        }

        string[][] badInvocations = [_statsBadArgs, _pruneBadArgs, _clearBadArgs, _clearDuplicateForceArgs];
        foreach (string[] badArgs in badInvocations)
        {
            using TestConsole badConsole = CreateConsole();
            Assert.Equal(1, await KernApp.RunAsync(badArgs, CreateOptions(badConsole), ct));
        }
    }

    [Fact]
    public async Task CacheStore_TelemetryOmitsKeyAndValue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using TelemetryCapture capture = new(KernDiagnostics.CacheName);

        FakeTimeProvider clock = new(_fixedNow);
        InMemoryCacheStore store = new(new KernCacheOptions { KeyPrefix = "telemetry" }, clock);
        byte[] secretBytes = Encoding.UTF8.GetBytes(_secretCacheValue);

        await store.SetAsync(_secretCacheKey, secretBytes, new DistributedCacheEntryOptions(), ct);
        byte[]? loaded = await store.GetAsync(_secretCacheKey, ct);
        byte[]? missing = await store.GetAsync("missing-secret-cache-key", ct);

        Assert.Equal(secretBytes, loaded);
        Assert.Null(missing);

        Activity[] activities = [.. capture.Activities];
        Assert.Contains(
            activities,
            static a =>
                string.Equals(a.OperationName, "kern.cache.set", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.cache.operation"), "set", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.cache.outcome"), "ok", StringComparison.Ordinal));
        Assert.Contains(
            activities,
            static a =>
                string.Equals(a.OperationName, "kern.cache.get", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.cache.operation"), "get", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.cache.outcome"), "hit", StringComparison.Ordinal));
        Assert.Contains(
            activities,
            static a =>
                string.Equals(a.OperationName, "kern.cache.get", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.cache.operation"), "get", StringComparison.Ordinal)
                && string.Equals(GetTagString(a, "kern.cache.outcome"), "miss", StringComparison.Ordinal));

        foreach (Activity activity in activities)
        {
            Assert.DoesNotContain(_secretCacheKey, activity.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_secretCacheValue, activity.DisplayName, StringComparison.OrdinalIgnoreCase);
            AssertTagsExclude([.. activity.TagObjects], _secretCacheKey, _secretCacheValue);
        }

        CapturedMeasurement<long>[] measurements = [.. capture.LongMeasurements];
        Assert.Contains(
            measurements,
            static m =>
                string.Equals(m.InstrumentName, "kern.cache.operations", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.cache.operation"), "set", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.cache.outcome"), "ok", StringComparison.Ordinal));
        Assert.Contains(
            measurements,
            static m =>
                string.Equals(m.InstrumentName, "kern.cache.operations", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.cache.operation"), "get", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.cache.outcome"), "hit", StringComparison.Ordinal));
        Assert.Contains(
            measurements,
            static m =>
                string.Equals(m.InstrumentName, "kern.cache.operations", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.cache.operation"), "get", StringComparison.Ordinal)
                && string.Equals(GetTagString(m.Tags, "kern.cache.outcome"), "miss", StringComparison.Ordinal));

        foreach (CapturedMeasurement<long> measurement in measurements)
        {
            AssertTagsExclude(measurement.Tags, _secretCacheKey, _secretCacheValue);
        }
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
