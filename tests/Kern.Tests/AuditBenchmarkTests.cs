using System.Diagnostics;
using System.Globalization;
using Kern.Core.Audit;
using Kern.Data.Audit;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class AuditBenchmarkTests
{
    [Fact]
    public async Task AuditRecord_InMemoryVsPostgres()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        InMemoryAuditStore inMemory = new(TimeProvider.System);
        await RunBenchAsync("InMemory", inMemory, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresAuditStore postgres = new(database.ConnectionString, ensureSchemaOnStart: true, useClientClock: false);
            await RunBenchAsync("PostgreSQL", postgres, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Audit Record [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }
    }

    [Fact]
    public async Task ConcurrentStress_RecordBatchQueryAndPrune_ZeroDataLoss()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        FakeTimeProvider inMemoryClock = new(HotPathBenchmarkMetrics.FixedNow.AddDays(-10));
        InMemoryAuditStore inMemory = new(inMemoryClock);
        await RunConcurrentStressAsync("InMemory", inMemory, inMemoryClock, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            FakeTimeProvider pgClock = new(HotPathBenchmarkMetrics.FixedNow.AddDays(-10));
            await using PostgresAuditStore postgres = new(
                database.ConnectionString,
                ensureSchemaOnStart: true,
                useClientClock: true,
                timeProvider: pgClock);
            await RunConcurrentStressAsync("PostgreSQL", postgres, pgClock, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Audit Concurrent Stress [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }
    }

    private static async Task RunBenchAsync(
        string driverLabel,
        IAuditStore store,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        KernAuditLog log = new(store, new KernAuditOptions(), TimeProvider.System);
        AuditEventInput input = new()
        {
            Action = "task.created",
            ActorType = AuditActorType.User,
            ActorId = "bench-user-1",
            ResourceType = "task",
            ResourceId = "42",
            Outcome = AuditOutcome.Success,
            Metadata = new Dictionary<string, string> { ["done"] = "false" },
        };

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Audit Record [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                AuditEvent evt = await log.RecordAsync(input, ct);
                Assert.True(evt.Id > 0);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private static async Task RunConcurrentStressAsync(
        string driverLabel,
        IAuditStore store,
        FakeTimeProvider clock,
        CancellationToken ct)
    {
        const int expiredCount = 200;
        const int writerCount = 16;
        const int batchesPerWriter = 10;
        const int eventsPerBatch = 25;
        const int totalLiveEvents = writerCount * batchesPerWriter * eventsPerBatch;
        const int readerCount = 4;

        await store.EnsureSchemaAsync(ct);
        KernAuditLog log = new(store, new KernAuditOptions { RetentionPeriod = TimeSpan.FromDays(5) }, clock);

        // Seed expired rows before advancing clock to "now".
        AuditEventInput[] expiredInputs = new AuditEventInput[expiredCount];
        for (int i = 0; i < expiredCount; i++)
        {
            expiredInputs[i] = new AuditEventInput
            {
                Action = "audit.expired_seed",
                ActorType = AuditActorType.System,
                ActorId = "seed-expired",
                ResourceType = "task",
                ResourceId = i.ToString(CultureInfo.InvariantCulture),
                Outcome = AuditOutcome.Success,
                Metadata = new Dictionary<string, string> { ["seed"] = "expired" },
            };
        }

        await log.RecordBatchAsync(expiredInputs, ct);
        clock.Advance(TimeSpan.FromDays(10));

        using CancellationTokenSource readersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long totalPruned = 0;
        int readerQueries = 0;
        int statsQueries = 0;
        double[] batchLatenciesMs = new double[writerCount * batchesPerWriter];

        long totalStart = Stopwatch.GetTimestamp();

        Task[] readerTasks = new Task[readerCount];
        for (int r = 0; r < readerCount; r++)
        {
            int readerId = r;
            readerTasks[r] = Task.Run(async () =>
            {
                while (!readersCts.IsCancellationRequested)
                {
                    try
                    {
                        IReadOnlyList<AuditEvent> page = await log.QueryAsync(new AuditQuery { Limit = 50 }, readersCts.Token);
                        Assert.NotNull(page);
                        Interlocked.Increment(ref readerQueries);

                        AuditStats stats = await log.GetStatsAsync(readersCts.Token);
                        Assert.True(stats.TotalCount >= 0);
                        Interlocked.Increment(ref statsQueries);

                        if (readerId == 0)
                        {
                            long pruned = await log.PruneAsync(TimeSpan.FromDays(5), readersCts.Token);
                            Interlocked.Add(ref totalPruned, pruned);
                        }
                    }
                    catch (OperationCanceledException) when (readersCts.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }, ct);
        }

        Task[] writerTasks = new Task[writerCount];
        for (int w = 0; w < writerCount; w++)
        {
            int writerId = w;
            writerTasks[w] = Task.Run(async () =>
            {
                for (int b = 0; b < batchesPerWriter; b++)
                {
                    AuditEventInput[] batch = new AuditEventInput[eventsPerBatch];
                    for (int i = 0; i < eventsPerBatch; i++)
                    {
                        string key = $"w{writerId}-b{b}-i{i}";
                        batch[i] = new AuditEventInput
                        {
                            Action = "task.stress_write",
                            ActorType = AuditActorType.User,
                            ActorId = $"stress-writer-{writerId}",
                            ResourceType = "task",
                            ResourceId = key,
                            ResourceKey = key,
                            Outcome = AuditOutcome.Success,
                            Metadata = new Dictionary<string, string> { ["correlation"] = key },
                        };
                    }

                    long opStart = Stopwatch.GetTimestamp();
                    IReadOnlyList<AuditEvent> written = await log.RecordBatchAsync(batch, ct);
                    batchLatenciesMs[(writerId * batchesPerWriter) + b] = Stopwatch.GetElapsedTime(opStart).TotalMilliseconds;
                    Assert.Equal(eventsPerBatch, written.Count);
                }
            }, ct);
        }

        await Task.WhenAll(writerTasks);
        await readersCts.CancelAsync();
        await Task.WhenAll(readerTasks);

        // Final prune pass guarantees expired seed rows are gone even if writers finished before reader 0 ran.
        totalPruned += await log.PruneAsync(TimeSpan.FromDays(5), ct);
        TimeSpan totalElapsed = Stopwatch.GetElapsedTime(totalStart);

        Array.Sort(batchLatenciesMs);
        double eventsPerSec = totalLiveEvents / Math.Max(totalElapsed.TotalSeconds, double.Epsilon);
        double p50 = batchLatenciesMs[(int)Math.Ceiling(0.50 * batchLatenciesMs.Length) - 1];
        double p95 = batchLatenciesMs[(int)Math.Ceiling(0.95 * batchLatenciesMs.Length) - 1];
        double p99 = batchLatenciesMs[(int)Math.Ceiling(0.99 * batchLatenciesMs.Length) - 1];

        AuditStats finalStats = await log.GetStatsAsync(ct);
        Assert.Equal(expiredCount, totalPruned);
        Assert.Equal(totalLiveEvents, finalStats.TotalCount);
        Assert.Equal(totalLiveEvents, finalStats.Last24HoursCount);

        IReadOnlyList<AuditEvent> remainingExpired = await log.QueryAsync(
            new AuditQuery { Action = "audit.expired_seed", Limit = 10 },
            ct);
        Assert.Empty(remainingExpired);

        // Verify every writer's 250 events survived with distinct correlation keys.
        HashSet<string> distinctKeys = new(StringComparer.Ordinal);
        for (int w = 0; w < writerCount; w++)
        {
            string writerHash = KernAuditRedactor.HashIdentifier($"stress-writer-{w}")!;
            IReadOnlyList<AuditEvent> writerEvents = await log.QueryAsync(
                new AuditQuery { ActorIdHash = writerHash, Limit = batchesPerWriter * eventsPerBatch + 50 },
                ct);
            Assert.Equal(batchesPerWriter * eventsPerBatch, writerEvents.Count);
            foreach (AuditEvent evt in writerEvents)
            {
                Assert.True(distinctKeys.Add(evt.Metadata["correlation"]), $"Duplicate correlation key {evt.Metadata["correlation"]}");
            }
        }

        Assert.Equal(totalLiveEvents, distinctKeys.Count);

        HotPathBenchmarkMetrics.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Audit stress [{driverLabel}]: {totalLiveEvents} events ({writerCount}x{batchesPerWriter}x{eventsPerBatch}) in {totalElapsed.TotalMilliseconds:F2} ms ({eventsPerSec:F0} events/s) | batch p50={p50:F2} ms p95={p95:F2} ms p99={p99:F2} ms | queries={readerQueries} stats={statsQueries} pruned={totalPruned}"));
    }
}
