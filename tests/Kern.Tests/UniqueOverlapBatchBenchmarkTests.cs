using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Batches;
using Kern.Jobs.Drivers;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class UniqueOverlapBatchBenchmarkTests
{
    [Fact]
    public async Task UniqueAndBatchHotPaths_InMemoryVsPostgres()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        await RunUniqueDispatchBenchAsync("InMemory", connectionString: null, warmup, iterations, ct);
        await RunBatchCreateCompleteBenchAsync("InMemory", new InMemoryJobBatchStore(TimeProvider.System), warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await RunUniqueDispatchBenchAsync("PostgreSQL", database.ConnectionString, warmup, iterations, ct);

            await using PostgresJobBatchStore pgBatchStore = new(database.ConnectionString, TimeProvider.System, useClientClock: false);
            await RunBatchCreateCompleteBenchAsync("PostgreSQL", pgBatchStore, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Unique/Batch Hot Paths [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }
    }

    private static async Task RunUniqueDispatchBenchAsync(
        string label,
        string? connectionString,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddKernJobs(jobs =>
        {
            jobs.PostgresConnectionString = connectionString;
            jobs.RegisterJob<BenchUniqueJob, BenchUniqueHandler>(
                name: "bench.unique",
                configure: static o => o.UniqueBy<BenchUniqueJob>(static j => j.Key, KernUniqueBehavior.Merge));
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IQueueDriver driver = provider.GetRequiredService<IQueueDriver>();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        await driver.EnsureSchemaAsync(ct);

        _ = await queue.DispatchAsync(new BenchUniqueJob("hot-key"), cancellationToken: ct);

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Unique Merge Dispatch [{label}]",
            warmup,
            iterations,
            async _ =>
            {
                QueueEnqueueResult res = await queue.DispatchAsync(new BenchUniqueJob("hot-key"), cancellationToken: ct);
                Assert.False(res.Enqueued);
                Assert.NotNull(res.JobId);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private static async Task RunBatchCreateCompleteBenchAsync(
        string label,
        IJobBatchStore store,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Batch Create+Complete [{label}]",
            warmup,
            iterations,
            async _iteration =>
            {
                Guid id = Guid.NewGuid();
                _ = await store.CreateBatchAsync(
                    new CreateBatchRequest(
                        id,
                        "bench-batch",
                        JobBatchMode.Batch,
                        AllowFailures: false,
                        [new JobBatchItemSpec("default", "bench.item", "{}", 1)],
                        null,
                        null,
                        null),
                    ct);
                BatchTransitionResult transition = await store.CompleteItemAsync(id, 0, ct);
                Assert.True(transition.BatchFinished);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private sealed record BenchUniqueJob(string Key) : IKernJob;
    private sealed class BenchUniqueHandler : IKernJobHandler<BenchUniqueJob>
    {
        public Task HandleAsync(BenchUniqueJob job, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
