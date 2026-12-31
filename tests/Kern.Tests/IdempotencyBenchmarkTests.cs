using Kern.Core.Idempotency;
using Kern.Data.Idempotency;
using Kern.Data.Testing;
using Kern.Redis.Drivers;

namespace Kern.Tests;

public sealed class IdempotencyBenchmarkTests
{
    [Fact]
    public async Task IdempotencyClaimCompleteReplay_InMemoryVsPostgresVsRedis()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        InMemoryIdempotencyStore inMemory = new(TimeProvider.System);
        await RunBenchAsync("InMemory", inMemory, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresIdempotencyStore postgres = new(database.ConnectionString, TimeProvider.System, useClientClock: false);
            await RunBenchAsync("PostgreSQL", postgres, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Idempotency Claim/Complete/Replay [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }

        string? redisUrl = HotPathBenchmarkMetrics.GetRedisConnectionString();
        if (redisUrl is not null)
        {
            await using RedisIdempotencyStore redis = new(
                redisUrl,
                TimeProvider.System,
                HotPathBenchmarkMetrics.CreateRedisPrefix("idem"),
                useClientClock: false);
            await RunBenchAsync("Redis", redis, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Idempotency Claim/Complete/Replay [Redis]", HotPathBenchmarkMetrics.RedisUrlEnvVar);
        }
    }

    private static async Task RunBenchAsync(
        string driverLabel,
        IIdempotencyStore store,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        string requestHash = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/tasks", "", "application/json", [1, 2, 3]);
        IdempotencyRecord record = new(
            201,
            "application/json",
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["Location"] = ["/api/tasks/1"] },
            """{"id":1,"title":"Benchmark"}"""u8.ToArray());
        TimeSpan inFlight = TimeSpan.FromMinutes(2);
        TimeSpan ttl = TimeSpan.FromHours(1);

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Idempotency Claim/Complete/Replay [{driverLabel}]",
            warmup,
            iterations,
            async i =>
            {
                string scopeHash = KernIdempotencyValidation.ComputeScopeHash($"bench-{i}", "user:1", "POST", "/api/tasks");
                Guid owner = Guid.NewGuid();
                IdempotencyClaimResult claim = await store.TryClaimAsync(scopeHash, requestHash, owner, inFlight, ct);
                Assert.Equal(IdempotencyClaimState.Claimed, claim.State);
                Assert.True(await store.CompleteAsync(scopeHash, owner, requestHash, record, ttl, ct));
                IdempotencyClaimResult replay = await store.TryClaimAsync(scopeHash, requestHash, Guid.NewGuid(), inFlight, ct);
                Assert.Equal(IdempotencyClaimState.Completed, replay.State);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }
}
