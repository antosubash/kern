using System.Diagnostics;
using System.Diagnostics.Metrics;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Core.Locks;
using Kern.Core.Locks.Commands;
using Kern.Data.Locks;
using Kern.Playground.Jobs;
using Kern.Playground.Services;
using Kern.Redis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;
using StackExchange.Redis;

namespace Kern.Tests;

public sealed class LockValidationAndCliTests
{
    private const string _secretPassword = "super-secret-pg-password-112233";

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has\0null")]
    [InlineData("has\nnewline")]
    [InlineData("has\ttab")]
    [InlineData("has\rcarriage")]
    public void ValidateName_RejectsBlankAndControlCharsWithoutEchoing(string badName)
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(() => KernLockValidation.ValidateName(badName));
        if (!string.IsNullOrEmpty(badName))
        {
            Assert.DoesNotContain(badName, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ValidateName_RejectsOversizedNameWithoutEchoing()
    {
        string tooLong = new('x', KernLockValidation.MaxNameLength + 1);
        ArgumentException ex = Assert.Throws<ArgumentException>(() => KernLockValidation.ValidateName(tooLong));
        Assert.DoesNotContain(tooLong, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateBounds_RejectsInvalidTtlWaitAndLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => KernLockValidation.ValidateTtl(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernLockValidation.ValidateTtl(TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernLockValidation.ValidateTtl(KernLockValidation.MaxTtl.Add(TimeSpan.FromMilliseconds(1))));

        Assert.Throws<ArgumentOutOfRangeException>(() => KernLockValidation.ValidateWait(TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernLockValidation.ValidateWait(KernLockValidation.MaxWait.Add(TimeSpan.FromMilliseconds(1))));

        Assert.Throws<ArgumentOutOfRangeException>(() => KernLockValidation.ValidateLimit(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernLockValidation.ValidateLimit(-5));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernLockValidation.ValidateLimit(KernLockValidation.MaxListLimit + 1));
    }

    [Fact]
    public void KernLocksValidator_RejectsBlankAndInvalidConnectionStringWithoutLeakingSecrets()
    {
        KernLocksValidator.Validate(new KernLocksOptions { PostgresConnectionString = null });

        KernStartupException blank = Assert.Throws<KernStartupException>(
            () => KernLocksValidator.Validate(new KernLocksOptions { PostgresConnectionString = "   " }));
        Assert.Single(blank.Errors);

        KernStartupException invalid = Assert.Throws<KernStartupException>(
            () => KernLocksValidator.Validate(new KernLocksOptions
            {
                PostgresConnectionString = $"not-valid-conn;Password={_secretPassword}",
            }));
        Assert.NotEmpty(invalid.Errors);
        Assert.DoesNotContain(_secretPassword, invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Telemetry_HashesLockNameAndNeverEmitsRawName()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string secretLockName = "tenant:99:payout-secret-key";
        string expectedHash = KernLockValidation.ComputeTelemetryHash(secretLockName);

        List<Activity> activities = [];
        List<(string Operation, string Outcome, string Hash)> metricSamples = [];
        object sync = new();

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => string.Equals(source.Name, KernDiagnostics.LocksName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (sync)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, KernDiagnostics.LocksName, StringComparison.Ordinal) &&
                string.Equals(instrument.Name, "kern.lock.operations", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string op = string.Empty;
            string outcome = string.Empty;
            string hash = string.Empty;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "kern.lock.operation")
                {
                    op = tag.Value?.ToString() ?? string.Empty;
                }
                else if (tag.Key == "kern.lock.outcome")
                {
                    outcome = tag.Value?.ToString() ?? string.Empty;
                }
                else if (tag.Key == "kern.lock.name_hash")
                {
                    hash = tag.Value?.ToString() ?? string.Empty;
                }
            }

            lock (sync)
            {
                metricSamples.Add((op, outcome, hash));
            }
        });
        meterListener.Start();

        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        InMemoryLockStore store = new(clock);
        KernLockManager manager = new(store, clock);

        await using (IKernLockLease lease = await manager.AcquireAsync(secretLockName, TimeSpan.FromMinutes(1), cancellationToken: ct))
        {
            Assert.Null(await manager.TryAcquireAsync(secretLockName, TimeSpan.FromMinutes(1), cancellationToken: ct));
            Assert.True(await lease.RenewAsync(TimeSpan.FromMinutes(2), ct));
            Assert.True(await lease.ReleaseAsync(ct));
        }

        Assert.NotEmpty(activities);
        foreach (Activity activity in activities)
        {
            Assert.DoesNotContain(secretLockName, activity.DisplayName, StringComparison.Ordinal);
            Assert.Equal(expectedHash, activity.GetTagItem("kern.lock.name_hash"));
            foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
            {
                Assert.DoesNotContain(secretLockName, tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal);
            }
        }

        Assert.Contains(metricSamples, s => s.Operation == "acquire" && s.Outcome == "acquired" && s.Hash == expectedHash);
        Assert.Contains(metricSamples, s => s.Operation == "acquire" && s.Outcome == "contended" && s.Hash == expectedHash);
        Assert.Contains(metricSamples, s => s.Operation == "renew" && s.Outcome == "renewed" && s.Hash == expectedHash);
        Assert.Contains(metricSamples, s => s.Operation == "release" && s.Outcome == "released" && s.Hash == expectedHash);
    }

    [Fact]
    public async Task CliCommands_ListAndForceRelease_EnforceFlagsAndRedactNames()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string secretName = "sensitive:cluster-rebalance";
        string shortHash = KernLockValidation.ComputeTelemetryHash(secretName);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero)));
        builder.Services.AddKernLocks();
        await using WebApplication app = builder.Build();

        LockListCommand listCmd = new();
        LockReleaseCommand releaseCmd = new();

        TestConsole emptyConsole = new();
        Assert.Equal(0, await listCmd.ExecuteAsync(CreateContext(app, [], emptyConsole), ct));
        Assert.Contains("No active distributed locks", emptyConsole.Output, StringComparison.Ordinal);

        IKernLock locks = app.Services.GetRequiredService<IKernLock>();
        IKernLockLease lease = await locks.AcquireAsync(secretName, TimeSpan.FromMinutes(2), cancellationToken: ct);
        Assert.Equal(1, lease.FencingToken);

        TestConsole listConsole = new();
        listConsole.Width(200);
        Assert.Equal(0, await listCmd.ExecuteAsync(CreateContext(app, ["--limit", "10"], listConsole), ct));
        Assert.Contains(shortHash, listConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(secretName, listConsole.Output, StringComparison.Ordinal);

        // Bad lock:list arguments
        Assert.Equal(1, await listCmd.ExecuteAsync(CreateContext(app, ["--bogus"], new TestConsole()), ct));
        Assert.Equal(1, await listCmd.ExecuteAsync(CreateContext(app, ["--limit", "0"], new TestConsole()), ct));
        Assert.Equal(1, await listCmd.ExecuteAsync(CreateContext(app, ["--limit"], new TestConsole()), ct));
        Assert.Equal(1, await listCmd.ExecuteAsync(CreateContext(app, ["--limit=1", "--limit=2"], new TestConsole()), ct));

        // lock:release must refuse missing --force and bad arguments
        TestConsole noForceConsole = new();
        Assert.Equal(1, await releaseCmd.ExecuteAsync(CreateContext(app, [secretName], noForceConsole), ct));
        Assert.Contains("--force", noForceConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(secretName, noForceConsole.Output, StringComparison.Ordinal);
        Assert.Equal(1, await releaseCmd.ExecuteAsync(CreateContext(app, [], new TestConsole()), ct));
        Assert.Equal(1, await releaseCmd.ExecuteAsync(CreateContext(app, [secretName, "--unknown"], new TestConsole()), ct));
        Assert.Equal(1, await releaseCmd.ExecuteAsync(CreateContext(app, [secretName, "--force", "--force"], new TestConsole()), ct));
        Assert.Equal(1, await releaseCmd.ExecuteAsync(CreateContext(app, [secretName, "extra", "--force"], new TestConsole()), ct));

        // Valid force release succeeds, redacts name, and preserves fencing counter.
        TestConsole releaseConsole = new();
        Assert.Equal(0, await releaseCmd.ExecuteAsync(CreateContext(app, [secretName, "--force"], releaseConsole), ct));
        Assert.Contains(shortHash, releaseConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(secretName, releaseConsole.Output, StringComparison.Ordinal);

        // Second release reports absent.
        Assert.Equal(1, await releaseCmd.ExecuteAsync(CreateContext(app, [secretName, "--force"], new TestConsole()), ct));

        await using IKernLockLease nextLease = await locks.AcquireAsync(secretName, TimeSpan.FromMinutes(1), cancellationToken: ct);
        Assert.Equal(2, nextLease.FencingToken);
    }

    [Fact]
    public async Task CliCommands_WhenUnregistered_ReturnNonZeroWarning()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        await using WebApplication app = builder.Build();

        Assert.Equal(1, await new LockListCommand().ExecuteAsync(CreateContext(app, [], new TestConsole()), ct));
        Assert.Equal(1, await new LockReleaseCommand().ExecuteAsync(CreateContext(app, ["any-lock", "--force"], new TestConsole()), ct));
    }

    [Fact]
    public async Task PlaygroundSummarizeTasksHandler_AcquiresLockAndSkipsWhenContended()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        InMemoryLockStore lockStore = new(clock);
        KernLockManager locks = new(lockStore, clock);
        InMemoryTaskRepository repository = new(clock);
        SummarizeTasksHandler handler = new(repository, locks, NullLogger<SummarizeTasksHandler>.Instance);

        await handler.HandleAsync(new SummarizeTasksJob("test-run"), ct);
        Assert.Empty(await lockStore.ListActiveAsync(10, ct));

        await using (IKernLockLease held = await locks.AcquireAsync(SummarizeTasksHandler.LockName, TimeSpan.FromMinutes(1), cancellationToken: ct))
        {
            await handler.HandleAsync(new SummarizeTasksJob("contended-run"), ct);
            IReadOnlyList<LockSummary> active = await lockStore.ListActiveAsync(10, ct);
            Assert.Single(active);
            Assert.Equal(held.OwnerToken, active[0].OwnerToken);
        }
    }

    [Fact]
    public async Task KernRedisPackage_ReplacesLockStoreOrderIndependently_AndHashesRedisKeys()
    {
        string? redisUrl = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(redisUrl), "KERN_TEST_REDIS_URL is not set.");

        CancellationToken ct = TestContext.Current.CancellationToken;
        string prefix = $"t{Guid.NewGuid():N}";
        const string secretLockName = "redis-secret-lock-name";

        using ConnectionMultiplexer mux = await ConnectionMultiplexer.ConnectAsync(redisUrl!);

        // Register KernRedisPackage BEFORE KernLocksPackage; Redis must still win.
        KernOptions options = new()
        {
            AppName = "LockRedisTest",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            Packages =
            {
                new KernRedisPackage(redis =>
                {
                    redis.ConnectionMultiplexer = mux;
                    redis.KeyPrefix = prefix;
                    redis.UseRealtime = false;
                    redis.UseCache = false;
                    redis.UseRateLimiting = false;
                    redis.UseAuthSessions = false;
                    redis.UseLocks = true;
                }),
                new KernLocksPackage(),
            },
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        ILockStore store = app.Services.GetRequiredService<ILockStore>();
        Assert.Equal("redis", store.DriverName);

        IKernLock locks = app.Services.GetRequiredService<IKernLock>();
        await using (IKernLockLease lease = await locks.AcquireAsync(secretLockName, TimeSpan.FromMinutes(1), cancellationToken: ct))
        {
            string nameHash = KernLockValidation.ComputeNameHash(secretLockName);
            string ns = $"{{{prefix}:lock}}";
            HashEntry[] entries = await mux.GetDatabase().HashGetAllAsync($"{ns}:lease:{nameHash}");
            Assert.NotEmpty(entries);
            foreach (HashEntry entry in entries)
            {
                Assert.DoesNotContain(secretLockName, entry.Name.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(secretLockName, entry.Value.ToString(), StringComparison.Ordinal);
            }

            // Fencing counter key must have no expiry (TimeToLive == null).
            TimeSpan? fenceTtl = await mux.GetDatabase().KeyTimeToLiveAsync($"{ns}:fence:{nameHash}");
            Assert.Null(fenceTtl);
            Assert.Equal(1, lease.FencingToken);
        }
    }

    private static KernCommandContext CreateContext(
        WebApplication app,
        IReadOnlyList<string> args,
        TestConsole console) =>
        new(app, args, console, [], TimeProvider.System, new KernOptions { AppName = "LockTests" });
}
