using Kern.Data.Testing;
using Kern.RateLimiting;
using Kern.RateLimiting.Stores;
using Kern.Redis.Drivers;
using Kern.Storage;
using Kern.Storage.Drivers;

namespace Kern.Tests;

public sealed class StorageAndRateLimitBenchmarkTests
{
    private static readonly Uri _dummyS3Endpoint = new("https://s3.local.invalid");

    [Fact]
    public async Task RateLimitFixedWindow_InMemoryVsPostgresVsRedis()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();
        int permitLimit = warmup + iterations + 1000;
        TimeSpan window = TimeSpan.FromHours(1);
        const string partitionKey = "bench-api:ip:198.51.100.42";

        InMemoryRateLimitStore inMemory = new(TimeProvider.System);
        await RunRateLimitBenchAsync("InMemory", inMemory, partitionKey, permitLimit, window, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresRateLimitStore postgres = new(database.ConnectionString, TimeProvider.System, useClientClock: false);
            await RunRateLimitBenchAsync("PostgreSQL", postgres, partitionKey, permitLimit, window, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Rate Limit Fixed Window [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }

        string? redisUrl = HotPathBenchmarkMetrics.GetRedisConnectionString();
        if (redisUrl is not null)
        {
            await using RedisRateLimitStore redis = new(
                redisUrl,
                TimeProvider.System,
                HotPathBenchmarkMetrics.CreateRedisPrefix("rl"),
                useClientClock: false);
            try
            {
                await RunRateLimitBenchAsync("Redis", redis, partitionKey, permitLimit, window, warmup, iterations, ct);
            }
            finally
            {
                _ = await redis.ResetPartitionAsync(partitionKey, ct);
            }
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Rate Limit Fixed Window [Redis]", HotPathBenchmarkMetrics.RedisUrlEnvVar);
        }
    }

    [Fact]
    public async Task StorageSignedUrlCreation_InMemoryVsLocalVsS3()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();
        TimeProvider timeProvider = TimeProvider.System;
        const string key = "documents/2026/quarterly-report.pdf";
        StorageSignedUrlOptions downloadOptions = new()
        {
            ExpiresIn = TimeSpan.FromMinutes(10),
            DownloadFileName = "quarterly-report.pdf",
        };
        StorageSignedUrlOptions uploadOptions = new()
        {
            ExpiresIn = TimeSpan.FromMinutes(10),
            ContentType = "application/pdf",
        };

        KernStorageOptions memoryOptions = new()
        {
            Driver = KernStorageDriver.InMemory,
            KeyPrefix = "bench",
            SigningSecret = "benchmark-only-signing-secret-material",
        };
        InMemoryStorage memoryStorage = new(memoryOptions, timeProvider);
        await RunStorageSignBenchAsync("InMemoryStorage", memoryStorage, key, downloadOptions, uploadOptions, warmup, iterations, ct);

        string tempRoot = Path.Combine(Path.GetTempPath(), $"kern-storage-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            KernStorageOptions localOptions = new()
            {
                Driver = KernStorageDriver.Local,
                LocalRootPath = tempRoot,
                KeyPrefix = "bench",
                SigningSecret = "benchmark-only-signing-secret-material",
            };
            LocalFileStorage localStorage = new(localOptions, timeProvider);
            await RunStorageSignBenchAsync("LocalFileStorage", localStorage, key, downloadOptions, uploadOptions, warmup, iterations, ct);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }

        // Uses a non-routable local endpoint and dummy credentials; SigV4 presigning performs no network I/O.
        KernStorageOptions s3Options = new()
        {
            Driver = KernStorageDriver.S3,
            KeyPrefix = "bench",
            S3 = new KernS3StorageOptions
            {
                Bucket = "kern-bench-bucket",
                Region = "us-east-1",
                ServiceUrl = _dummyS3Endpoint,
                ForcePathStyle = true,
                AccessKeyId = "BENCH_ACCESS_KEY_ID",
                SecretAccessKey = "BENCH_SECRET_ACCESS_KEY",
            },
        };
        using S3Storage s3Storage = new(s3Options, timeProvider);
        await RunStorageSignBenchAsync("S3Storage (offline SigV4)", s3Storage, key, downloadOptions, uploadOptions, warmup, iterations, ct);
    }

    private static async Task RunRateLimitBenchAsync(
        string driverLabel,
        IRateLimitStore store,
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Rate Limit FixedWindow Allow [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                RateLimitAcquireResult acquired = await store.TryAcquireFixedWindowAsync(
                    partitionKey,
                    permitLimit,
                    window,
                    permitCount: 1,
                    ct);
                Assert.True(acquired.Acquired);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private static async Task RunStorageSignBenchAsync(
        string driverLabel,
        IKernStorage storage,
        string key,
        StorageSignedUrlOptions downloadOptions,
        StorageSignedUrlOptions uploadOptions,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        HotPathBenchmarkMetrics.BenchmarkResult downloadResult = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Storage Sign Download [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                StorageSignedUrl signed = await storage.CreateSignedDownloadUrlAsync(key, downloadOptions, ct);
                Assert.Equal("GET", signed.Method);
            });

        HotPathBenchmarkMetrics.BenchmarkResult uploadResult = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Storage Sign Upload [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                StorageSignedUrl signed = await storage.CreateSignedUploadUrlAsync(key, uploadOptions, ct);
                Assert.Equal("PUT", signed.Method);
            });

        HotPathBenchmarkMetrics.WriteResult(downloadResult);
        HotPathBenchmarkMetrics.WriteResult(uploadResult);
    }
}
