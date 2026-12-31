using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Kern.Data.Locks;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Batches;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

[Collection(SoakTestGroup.Name)]
[Trait("Category", "Soak")]
public sealed class JobBatchSoakTests
{
    [Fact]
    public async Task ChainsAndBatches_ConcurrentWorkers_CompletesAllWithExactCallbacks()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        int batchCount = SoakTestHarness.ReadPositiveIntEnv("KERN_SOAK_BATCH_COUNT", 20);
        int chainCount = SoakTestHarness.ReadPositiveIntEnv("KERN_SOAK_CHAIN_COUNT", 20);
        int workerCount = Math.Min(4, SoakTestHarness.ReadPositiveIntEnv("KERN_SOAK_WORKERS", 4));

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            SoakTestHarness.GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        string pooledConnectionString = SoakTestHarness.WithPooling(database.ConnectionString, maxPoolSize: 16);
        BatchSoakRecorder recorder = new();

        await using ServiceProvider producerProvider = CreateProvider(pooledConnectionString, "batch-soak-producer", recorder);
        IQueueDriver producerDriver = producerProvider.GetRequiredService<IQueueDriver>();
        IJobBatchStore producerBatchStore = producerProvider.GetRequiredService<IJobBatchStore>();
        IKernJobBatches batches = producerProvider.GetRequiredService<IKernJobBatches>();
        await producerDriver.EnsureSchemaAsync(cancellationToken);
        await producerBatchStore.EnsureSchemaAsync(cancellationToken);

        List<Guid> allBatchIds = new(batchCount + chainCount);
        int expectedItems = 0;

        for (int b = 0; b < batchCount; b++)
        {
            JobBatchBuilder builder = batches.Batch($"soak-batch-{b}");
            for (int i = 0; i < 4; i++)
            {
                builder.Add(new BatchSoakItemJob($"b:{b}:{i}"));
                expectedItems++;
            }

            builder.Then(new BatchSoakCallbackJob($"b:{b}:then"));
            builder.Finally(new BatchSoakCallbackJob($"b:{b}:finally"));
            allBatchIds.Add((await builder.DispatchAsync(cancellationToken)).BatchId);
        }

        for (int c = 0; c < chainCount; c++)
        {
            JobBatchBuilder builder = batches.Chain($"soak-chain-{c}");
            for (int i = 0; i < 3; i++)
            {
                builder.Add(new BatchSoakItemJob($"c:{c}:{i}"));
                expectedItems++;
            }

            builder.Then(new BatchSoakCallbackJob($"c:{c}:then"));
            builder.Finally(new BatchSoakCallbackJob($"c:{c}:finally"));
            allBatchIds.Add((await builder.DispatchAsync(cancellationToken)).BatchId);
        }

        int expectedCallbacks = (batchCount + chainCount) * 2;
        Stopwatch watch = Stopwatch.StartNew();

        List<ServiceProvider> workerProviders = new(workerCount);
        try
        {
            for (int w = 1; w <= workerCount; w++)
            {
                workerProviders.Add(CreateProvider(pooledConnectionString, $"batch-soak-worker-{w}", recorder));
            }

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

            Task[] workerTasks = workerProviders
                .Select(p => p.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token))
                .ToArray();

            try
            {
                while (recorder.ItemCount < expectedItems || recorder.CallbackCount < expectedCallbacks)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), timeoutCts.Token);
                }

                await SoakTestHarness.WaitForEmptyQueueAsync(producerDriver, workerTasks, timeoutCts.Token);
            }
            finally
            {
                await workerCts.CancelAsync();
                await Task.WhenAll(workerTasks);
            }
        }
        finally
        {
            watch.Stop();
            foreach (ServiceProvider provider in workerProviders)
            {
                await provider.DisposeAsync();
            }
        }

        SoakTestHarness.Log(string.Create(
            CultureInfo.InvariantCulture,
            $"[soak:batches] batches={batchCount} chains={chainCount} items={expectedItems} callbacks={expectedCallbacks} workers={workerCount} elapsedMs={watch.Elapsed.TotalMilliseconds:F1}"));

        Assert.Equal(expectedItems, recorder.ItemCount);
        Assert.Equal(expectedCallbacks, recorder.CallbackCount);

        foreach (Guid id in allBatchIds)
        {
            JobBatchProgress? progress = await batches.GetProgressAsync(id, cancellationToken);
            Assert.NotNull(progress);
            Assert.Equal(JobBatchStatus.Completed, progress.Status);
            Assert.Equal(100, progress.ProgressPercent);
        }

        QueueSizes sizes = await producerDriver.GetSizesAsync("default", cancellationToken);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);
    }

    private static ServiceProvider CreateProvider(string connectionString, string workerId, BatchSoakRecorder recorder)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(recorder);
        services.AddKernLocks(l => l.PostgresConnectionString = connectionString);
        services.AddKernJobs(jobs =>
        {
            jobs.PostgresConnectionString = connectionString;
            jobs.WorkerId = workerId;
            jobs.MaxConcurrency = 4;
            jobs.BatchSize = 16;
            jobs.IdlePollMin = TimeSpan.FromMilliseconds(10);
            jobs.IdlePollMax = TimeSpan.FromMilliseconds(50);
            jobs.RegisterJob<BatchSoakItemJob, BatchSoakItemHandler>(name: "soak.batch-item");
            jobs.RegisterJob<BatchSoakCallbackJob, BatchSoakCallbackHandler>(name: "soak.batch-callback");
        });
        return services.BuildServiceProvider();
    }

    private sealed class BatchSoakRecorder
    {
        private readonly ConcurrentDictionary<string, int> _items = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _callbacks = new(StringComparer.Ordinal);

        public int ItemCount => _items.Count;

        public int CallbackCount => _callbacks.Count;

        public void RecordItem(string key) => _items.AddOrUpdate(key, 1, static (_, c) => c + 1);

        public void RecordCallback(string key) => _callbacks.AddOrUpdate(key, 1, static (_, c) => c + 1);
    }

    private sealed record BatchSoakItemJob(string Key) : IKernJob;
    private sealed class BatchSoakItemHandler(BatchSoakRecorder recorder) : IKernJobHandler<BatchSoakItemJob>
    {
        public Task HandleAsync(BatchSoakItemJob job, CancellationToken cancellationToken)
        {
            recorder.RecordItem(job.Key);
            return Task.CompletedTask;
        }
    }

    private sealed record BatchSoakCallbackJob(string Key) : IKernJob;
    private sealed class BatchSoakCallbackHandler(BatchSoakRecorder recorder) : IKernJobHandler<BatchSoakCallbackJob>
    {
        public Task HandleAsync(BatchSoakCallbackJob job, CancellationToken cancellationToken)
        {
            recorder.RecordCallback(job.Key);
            return Task.CompletedTask;
        }
    }
}
