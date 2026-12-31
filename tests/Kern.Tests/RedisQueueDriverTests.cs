using System.Text.Json;
using Kern.Core;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Redis;
using Kern.Redis.Drivers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Kern.Tests;

public sealed class RedisQueueDriverTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void KernRedisOptions_UseQueue_DefaultsToFalse()
    {
        KernRedisOptions options = new();
        Assert.False(options.UseQueue);
    }

    [Fact]
    public async Task RedisQueueDriver_FullLifecycle_PushReserveRenewReapAckReleaseFailRetryForgetAndClear()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string prefix = $"tq{Guid.NewGuid():N}";
        FakeTimeProvider timeProvider = new(_fixedNow);

        await using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(redisUrl);
        await using RedisQueueDriver driver = new(connection, timeProvider, prefix, useClientClock: true);

        try
        {
            await driver.EnsureSchemaAsync(ct);

            // 1. Push + sizes + delayed visibility.
            const string queue = "redis:lifecycle";
            QueueEnqueueResult delayedPush = await driver.PushAsync(
                new QueueEnqueueItem(queue, "job.delayed", "{\"v\":1}", 3, TimeSpan.FromSeconds(30), null),
                ct);
            Assert.True(delayedPush.Enqueued);
            Assert.NotNull(delayedPush.JobId);

            QueueSizes beforeAdvance = await driver.GetSizesAsync(queue, ct);
            Assert.Equal(0, beforeAdvance.Pending);
            Assert.Equal(1, beforeAdvance.Delayed);
            Assert.Empty(await driver.ReserveBatchAsync(queue, 5, TimeSpan.FromSeconds(30), "w1", ct));

            timeProvider.Advance(TimeSpan.FromSeconds(31));
            QueueSizes afterAdvance = await driver.GetSizesAsync(queue, ct);
            Assert.Equal(1, afterAdvance.Pending);
            Assert.Equal(0, afterAdvance.Delayed);

            // 2. Reserve, renew, reap expired lease, and verify stale lease fencing.
            ReservedJob job1 = Assert.Single(await driver.ReserveBatchAsync(queue, 5, TimeSpan.FromSeconds(30), "w1", ct));
            Assert.Equal(1, job1.Attempts);

            timeProvider.Advance(TimeSpan.FromSeconds(20));
            Assert.True(await driver.RenewLeaseAsync(job1.Id, job1.LeaseToken, TimeSpan.FromSeconds(30), ct));

            timeProvider.Advance(TimeSpan.FromSeconds(15));
            Assert.Equal(0, await driver.ReapExpiredLeasesAsync(ct));

            timeProvider.Advance(TimeSpan.FromSeconds(20));
            Assert.Equal(1, await driver.ReapExpiredLeasesAsync(ct));

            ReservedJob job2 = Assert.Single(await driver.ReserveBatchAsync(queue, 5, TimeSpan.FromSeconds(30), "w2", ct));
            Assert.Equal(job1.Id, job2.Id);
            Assert.NotEqual(job1.LeaseToken, job2.LeaseToken);
            Assert.Equal(2, job2.Attempts);

            // Stale lease token must be fenced out of every mutating operation.
            Assert.False(await driver.RenewLeaseAsync(job1.Id, job1.LeaseToken, TimeSpan.FromSeconds(30), ct));
            Assert.False(await driver.AckAsync(job1.Id, job1.LeaseToken, ct));
            Assert.False(await driver.ReleaseAsync(job1.Id, job1.LeaseToken, TimeSpan.Zero, ct));
            Assert.False(await driver.FailAsync(job1.Id, job1.LeaseToken, "Stale", "ignored", ct));

            // 3. Release with preserveAttempt, then release with delay, then ack.
            Assert.True(await driver.ReleaseAsync(job2.Id, job2.LeaseToken, TimeSpan.Zero, ct, preserveAttempt: true));
            ReservedJob preserved = Assert.Single(await driver.ReserveBatchAsync(queue, 1, TimeSpan.FromSeconds(30), "w2", ct));
            Assert.Equal(2, preserved.Attempts);

            Assert.True(await driver.ReleaseAsync(preserved.Id, preserved.LeaseToken, TimeSpan.FromSeconds(15), ct));
            Assert.Equal(1, (await driver.GetSizesAsync(queue, ct)).Delayed);
            timeProvider.Advance(TimeSpan.FromSeconds(16));

            ReservedJob readyAgain = Assert.Single(await driver.ReserveBatchAsync(queue, 1, TimeSpan.FromSeconds(30), "w2", ct));
            Assert.True(await driver.AckAsync(readyAgain.Id, readyAgain.LeaseToken, ct));
            Assert.Equal(0, (await driver.GetSizesAsync(queue, ct)).Reserved);

            // 4. Deduplication + lookup + release on Ack.
            QueueEnqueueResult dup1 = await driver.PushAsync(
                new QueueEnqueueItem(queue, "job.uniq", "{\"n\":1}", 3, TimeSpan.Zero, "uniq-key"),
                ct);
            QueueEnqueueResult dup2 = await driver.PushAsync(
                new QueueEnqueueItem(queue, "job.uniq", "{\"n\":2}", 3, TimeSpan.Zero, "uniq-key"),
                ct);
            Assert.True(dup1.Enqueued);
            Assert.False(dup2.Enqueued);
            Assert.Equal(dup1.JobId, await driver.FindByDeduplicationKeyAsync(queue, "uniq-key", ct));
            Assert.Null(await driver.FindByDeduplicationKeyAsync(queue, "missing", ct));

            ReservedJob uniqReserved = Assert.Single(await driver.ReserveBatchAsync(queue, 1, TimeSpan.FromSeconds(30), "w1", ct));
            Assert.True(await driver.AckAsync(uniqReserved.Id, uniqReserved.LeaseToken, ct));
            Assert.Null(await driver.FindByDeduplicationKeyAsync(queue, "uniq-key", ct));

            // 5. Fail, GetFailed, RetryFailed (single + all), ForgetFailed (single + all).
            _ = await driver.PushAsync(new QueueEnqueueItem(queue, "job.fail", "{\"id\":10}", 3, TimeSpan.Zero, null), ct);
            _ = await driver.PushAsync(new QueueEnqueueItem(queue, "job.fail", "{\"id\":20}", 3, TimeSpan.Zero, null), ct);
            IReadOnlyList<ReservedJob> pair = await driver.ReserveBatchAsync(queue, 2, TimeSpan.FromSeconds(30), "w1", ct);
            Assert.Equal(2, pair.Count);
            Assert.True(await driver.FailAsync(pair[0].Id, pair[0].LeaseToken, "TestEx", "first failed", ct));
            Assert.True(await driver.FailAsync(pair[1].Id, pair[1].LeaseToken, "TestEx", "second failed", ct));

            Assert.Equal(2, (await driver.GetSizesAsync(queue, ct)).Failed);
            IReadOnlyList<FailedJobRecord> failed = await driver.GetFailedAsync(10, ct);
            Assert.Equal(2, failed.Count);
            Assert.Equal(0, await driver.RetryFailedAsync(999999, ct));
            Assert.Equal(1, await driver.RetryFailedAsync(failed[0].Id, ct));
            Assert.Equal(1, (await driver.GetSizesAsync(queue, ct)).Pending);
            Assert.Equal(1, (await driver.GetSizesAsync(queue, ct)).Failed);

            Assert.Equal(1, await driver.ForgetFailedAsync(failed[1].Id, ct));
            Assert.Equal(0, (await driver.GetSizesAsync(queue, ct)).Failed);

            // 6. Clear isolates target queue.
            _ = await driver.PushAsync(new QueueEnqueueItem("redis:other", "job.other", "{}", 3, TimeSpan.Zero, null), ct);
            Assert.Equal(1, await driver.ClearAsync(queue, ct));
            Assert.Equal(1, (await driver.GetSizesAsync("redis:other", ct)).Pending);
            Assert.Equal(1, await driver.ClearAsync("redis:other", ct));
        }
        finally
        {
            await DeletePrefixedKeysAsync(connection, $"{{{prefix}:jobs}}:*");
        }
    }

    [Fact]
    public async Task RedisQueueDriver_DebounceReplaceExisting_UpdatesPayloadAndSlidesWindow()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string prefix = $"tqd{Guid.NewGuid():N}";
        FakeTimeProvider timeProvider = new(_fixedNow);

        await using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(redisUrl);
        await using RedisQueueDriver driver = new(connection, timeProvider, prefix, useClientClock: true);

        try
        {
            const string queue = "redis:debounce";
            QueueEnqueueResult first = await driver.PushAsync(
                new QueueEnqueueItem(queue, "job.reindex", "{\"v\":1}", 3, TimeSpan.FromSeconds(10), "deb:1", ReplaceExisting: true),
                ct);
            Assert.True(first.Enqueued);

            timeProvider.Advance(TimeSpan.FromSeconds(6));
            QueueEnqueueResult second = await driver.PushAsync(
                new QueueEnqueueItem(queue, "job.reindex", "{\"v\":2}", 3, TimeSpan.FromSeconds(10), "deb:1", ReplaceExisting: true),
                ct);
            Assert.True(second.Enqueued);
            Assert.Equal(first.JobId, second.JobId);

            // Still delayed 5s after second push (past original 10s window).
            timeProvider.Advance(TimeSpan.FromSeconds(5));
            Assert.Empty(await driver.ReserveBatchAsync(queue, 5, TimeSpan.FromSeconds(30), "w1", ct));

            // Ready 6s later with replaced payload v=2.
            timeProvider.Advance(TimeSpan.FromSeconds(6));
            ReservedJob claimed = Assert.Single(await driver.ReserveBatchAsync(queue, 5, TimeSpan.FromSeconds(30), "w1", ct));
            using JsonDocument doc = JsonDocument.Parse(claimed.PayloadJson);
            Assert.Equal(2, doc.RootElement.GetProperty("v").GetInt32());
            Assert.True(await driver.AckAsync(claimed.Id, claimed.LeaseToken, ct));
        }
        finally
        {
            await DeletePrefixedKeysAsync(connection, $"{{{prefix}:jobs}}:*");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KernRedisPackage_UseQueueToggle_ControlsDriverReplacement(bool useQueue)
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string prefix = $"tqp{Guid.NewGuid():N}";

        KernOptions kernOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };

        kernOptions.Packages.Add(new KernJobsPackage(static _ => { }));
        kernOptions.Packages.Add(new KernRedisPackage(redis =>
        {
            redis.ConnectionString = redisUrl;
            redis.KeyPrefix = prefix;
            redis.UseRealtime = false;
            redis.UseCache = false;
            redis.UseRateLimiting = false;
            redis.UseAuthSessions = false;
            redis.UseLocks = false;
            redis.UseIdempotency = false;
            redis.UseMaintenance = false;
            redis.UseQueue = useQueue;
        }));

        await using WebApplication app = KernApp.Build([], kernOptions);
        await app.StartAsync(ct);

        IQueueDriver driver = app.Services.GetRequiredService<IQueueDriver>();
        if (useQueue)
        {
            Assert.IsType<RedisQueueDriver>(driver);
        }
        else
        {
            Assert.IsType<InMemoryQueueDriver>(driver);
        }

        await app.StopAsync(ct);
    }

    private static async Task DeletePrefixedKeysAsync(ConnectionMultiplexer connection, string pattern)
    {
        IDatabase database = connection.GetDatabase();
        foreach (System.Net.EndPoint endpoint in connection.GetEndPoints())
        {
            IServer server = connection.GetServer(endpoint);
            List<RedisKey> batch = [];
            await foreach (RedisKey key in server.KeysAsync(pattern: pattern, pageSize: 250))
            {
                batch.Add(key);
                if (batch.Count >= 250)
                {
                    await database.KeyDeleteAsync([.. batch]);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await database.KeyDeleteAsync([.. batch]);
            }
        }
    }

    private static string GetRedisConnectionStringOrSkip()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(configured),
            "KERN_TEST_REDIS_URL is not set; skipping Redis queue driver test.");
        return configured!;
    }
}
