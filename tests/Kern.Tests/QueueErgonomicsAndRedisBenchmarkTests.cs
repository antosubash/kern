using Kern.Core;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Middleware;
using Kern.Jobs.Worker;
using Kern.Redis.Drivers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Kern.Tests;

public sealed class QueueErgonomicsAndRedisBenchmarkTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    [Fact]
    public void MiddlewareValidation_RejectsNullNonMiddlewareAbstractAndOpenGeneric()
    {
        KernJobsOptions options = new();
        options.MiddlewareTypes.Add(null!);
        options.MiddlewareTypes.Add(typeof(string));
        options.MiddlewareTypes.Add(typeof(IKernJobMiddleware));
        options.MiddlewareTypes.Add(typeof(AbstractJobMiddleware));
        options.MiddlewareTypes.Add(typeof(OpenGenericMiddleware<>));

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernJobsValidator.Validate(options));
        Assert.True(ex.Errors.Count >= 5);
    }

    [Fact]
    public async Task DisposableMiddleware_IsDisposedWithJobScope()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DisposalTracker tracker = new();

        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(tracker);
        services.AddKernJobs(static jobs =>
        {
            jobs.EnableEmbeddedWorker = false;
            jobs.RegisterJob<BenchJob, NoopBenchJobHandler>("bench.job");
            jobs.UseMiddleware<DisposableJobMiddleware>();
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernQueue queue = sp.GetRequiredService<IKernQueue>();
        _ = await queue.DispatchAsync(new BenchJob(1), cancellationToken: ct);

        KernQueueWorker worker = sp.GetRequiredService<KernQueueWorker>();
        int processed = await worker.ProcessOnceAsync("default", ct);
        Assert.Equal(1, processed);
        Assert.Equal(1, tracker.DisposedCount);
    }

    [Fact]
    public async Task DebounceReplaceExisting_AndBulkReplace_NeverMutatesReservedInFlightJobs_AllDrivers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));

        // 1. InMemory
        await VerifyDebounceInvariantsAsync(new InMemoryQueueDriver(clock), clock, ct);

        // 2. PostgreSQL
        string pgAdmin = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(pgAdmin, cancellationToken: ct);
        await using PostgresQueueDriver pgDriver = new(database.ConnectionString, clock, useClientClock: true);
        await pgDriver.EnsureSchemaAsync(ct);
        await VerifyDebounceInvariantsAsync(pgDriver, clock, ct);

        // 3. Redis (when available)
        string? redisUrl = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
        if (!string.IsNullOrWhiteSpace(redisUrl))
        {
            await using ConnectionMultiplexer mux = await ConnectionMultiplexer.ConnectAsync(redisUrl);
            string prefix = $"kern-deb-{Guid.NewGuid():N}";
            RedisQueueDriver redisDriver = new(mux, clock, prefix, useClientClock: true);
            await VerifyDebounceInvariantsAsync(redisDriver, clock, ct);

            // Large long.MaxValue IDs must return 0 without Lua numeric overflow.
            Assert.Equal(0, await redisDriver.RetryFailedAsync(long.MaxValue, ct));
            Assert.Equal(0, await redisDriver.ForgetFailedAsync(long.MaxValue, ct));
            Assert.Equal(0, await redisDriver.RetryFailedAsync(0, ct));
            _ = await redisDriver.ClearAsync("deb", ct);
        }
    }

    [Fact]
    public async Task QueueDrivers_ConcurrentStressAndBenchmark_InMemoryVsPostgresVsRedis()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        await RunQueueBenchAsync("InMemory", new InMemoryQueueDriver(TimeProvider.System), Math.Min(warmup, 20), iterations, ct);

        string pgAdmin = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(pgAdmin, cancellationToken: ct);
        await using PostgresQueueDriver pgDriver = new(database.ConnectionString, TimeProvider.System, useClientClock: false);
        await pgDriver.EnsureSchemaAsync(ct);
        await RunQueueBenchAsync("PostgreSQL", pgDriver, Math.Min(warmup, 20), Math.Min(iterations, 100), ct);

        string? redisUrl = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
        if (!string.IsNullOrWhiteSpace(redisUrl))
        {
            await using ConnectionMultiplexer mux = await ConnectionMultiplexer.ConnectAsync(redisUrl);
            string prefix = $"kern-qbench-{Guid.NewGuid():N}";
            RedisQueueDriver redisDriver = new(mux, TimeProvider.System, prefix, useClientClock: false);
            await RunQueueBenchAsync("Redis", redisDriver, Math.Min(warmup, 20), Math.Min(iterations, 200), ct);

            // Concurrent 4-worker stress test: 200 jobs processed exactly once.
            const int totalJobs = 200;
            const int workers = 4;
            for (int i = 0; i < totalJobs; i++)
            {
                _ = await redisDriver.PushAsync(
                    new QueueEnqueueItem("stress", "bench.job", $"{{\"id\":{i}}}", 3, TimeSpan.Zero, null),
                    ct);
            }

            int processedCount = 0;
            Task[] workerTasks = new Task[workers];
            for (int w = 0; w < workers; w++)
            {
                string workerId = $"worker-{w}";
                workerTasks[w] = Task.Run(async () =>
                {
                    while (true)
                    {
                        IReadOnlyList<ReservedJob> batch = await redisDriver.ReserveBatchAsync(
                            "stress",
                            batchSize: 8,
                            TimeSpan.FromSeconds(30),
                            workerId,
                            ct);
                        if (batch.Count == 0)
                        {
                            break;
                        }

                        foreach (ReservedJob job in batch)
                        {
                            bool acked = await redisDriver.AckAsync(job.Id, job.LeaseToken, ct);
                            Assert.True(acked);
                            Interlocked.Increment(ref processedCount);
                        }
                    }
                }, ct);
            }

            await Task.WhenAll(workerTasks);
            Assert.Equal(totalJobs, processedCount);
            _ = await redisDriver.ClearAsync("stress", ct);
        }
    }

    private static async Task VerifyDebounceInvariantsAsync(
        IQueueDriver driver,
        FakeTimeProvider clock,
        CancellationToken ct)
    {
        // Bulk replace updates pending payload atomically.
        _ = await driver.PushBulkAsync(
            [
                new QueueEnqueueItem("deb", "bench.job", "{\"id\":1}", 3, TimeSpan.FromSeconds(5), "deb:key:1", ReplaceExisting: true),
                new QueueEnqueueItem("deb", "bench.job", "{\"id\":2}", 3, TimeSpan.FromSeconds(10), "deb:key:1", ReplaceExisting: true),
            ],
            ct);

        clock.Advance(TimeSpan.FromSeconds(11));
        IReadOnlyList<ReservedJob> reserved = await driver.ReserveBatchAsync("deb", 1, TimeSpan.FromSeconds(30), "w1", ct);
        ReservedJob inFlight = Assert.Single(reserved);
        using System.Text.Json.JsonDocument payloadDoc = System.Text.Json.JsonDocument.Parse(inFlight.PayloadJson);
        Assert.Equal(2, payloadDoc.RootElement.GetProperty("id").GetInt32());

        // ReplaceExisting while job is RESERVED (in-flight) must NOT mutate or create a duplicate.
        QueueEnqueueResult suppressed = await driver.PushAsync(
            new QueueEnqueueItem("deb", "bench.job", "{\"id\":3}", 3, TimeSpan.FromSeconds(5), "deb:key:1", ReplaceExisting: true),
            ct);
        Assert.False(suppressed.Enqueued);

        Assert.True(await driver.AckAsync(inFlight.Id, inFlight.LeaseToken, ct));
    }

    private static async Task RunQueueBenchAsync(
        string label,
        IQueueDriver driver,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Queue Push+Reserve+Ack [{label}]",
            warmup,
            iterations,
            async i =>
            {
                QueueEnqueueResult pushed = await driver.PushAsync(
                    new QueueEnqueueItem("bench", "bench.job", $"{{\"id\":{i}}}", 3, TimeSpan.Zero, null),
                    ct);
                Assert.True(pushed.Enqueued);

                IReadOnlyList<ReservedJob> batch = await driver.ReserveBatchAsync(
                    "bench",
                    1,
                    TimeSpan.FromSeconds(30),
                    "bench-worker",
                    ct);
                ReservedJob job = Assert.Single(batch);
                Assert.True(await driver.AckAsync(job.Id, job.LeaseToken, ct));
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private sealed record BenchJob(int Id) : IKernJob;

    private sealed class NoopBenchJobHandler : IKernJobHandler<BenchJob>
    {
        public Task HandleAsync(BenchJob job, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private abstract class AbstractJobMiddleware : IKernJobMiddleware
    {
        public abstract Task InvokeAsync(KernJobMiddlewareContext context, Func<CancellationToken, Task> next, CancellationToken cancellationToken);
    }

    private sealed class OpenGenericMiddleware<T> : IKernJobMiddleware
    {
        public Task InvokeAsync(KernJobMiddlewareContext context, Func<CancellationToken, Task> next, CancellationToken cancellationToken) =>
            next(cancellationToken);
    }

    private sealed class DisposalTracker
    {
        public int DisposedCount;
    }

    private sealed class DisposableJobMiddleware : IKernJobMiddleware, IDisposable
    {
        private readonly DisposalTracker _tracker;

        public DisposableJobMiddleware(DisposalTracker tracker) => _tracker = tracker;

        public Task InvokeAsync(KernJobMiddlewareContext context, Func<CancellationToken, Task> next, CancellationToken cancellationToken) =>
            next(cancellationToken);

        public void Dispose() => Interlocked.Increment(ref _tracker.DisposedCount);
    }
}
