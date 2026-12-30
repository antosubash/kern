using Kern.Core.Locks;
using Kern.Data.Locks;
using Kern.Data.Testing;
using Kern.Redis.Drivers;

namespace Kern.Tests;

public sealed class LockBenchmarkTests
{
    [Fact]
    public async Task LockAcquireRelease_InMemoryVsPostgresVsRedis()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();
        const string lockName = "bench:critical-section";
        TimeSpan ttl = TimeSpan.FromSeconds(30);

        InMemoryLockStore inMemory = new(TimeProvider.System);
        await RunBenchAsync("InMemory", inMemory, lockName, ttl, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresLockStore postgres = new(database.ConnectionString, TimeProvider.System, useClientClock: false);
            await RunBenchAsync("PostgreSQL", postgres, lockName, ttl, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Lock Acquire/Release [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }

        string? redisUrl = HotPathBenchmarkMetrics.GetRedisConnectionString();
        if (redisUrl is not null)
        {
            await using RedisLockStore redis = new(
                redisUrl,
                TimeProvider.System,
                HotPathBenchmarkMetrics.CreateRedisPrefix("lock"),
                useClientClock: false);
            await RunBenchAsync("Redis", redis, lockName, ttl, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Lock Acquire/Release [Redis]", HotPathBenchmarkMetrics.RedisUrlEnvVar);
        }
    }

    private static async Task RunBenchAsync(
        string driverLabel,
        ILockStore store,
        string lockName,
        TimeSpan ttl,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        Guid owner = Guid.NewGuid();

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Lock Acquire/Release [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                LockAcquireResult acquired = await store.TryAcquireAsync(lockName, owner, ttl, ct);
                Assert.True(acquired.Acquired);
                Assert.True(await store.ReleaseAsync(lockName, owner, acquired.FencingToken, ct));
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }
}
