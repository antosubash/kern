using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Kern.Cache;
using Kern.RateLimiting;
using Kern.Realtime;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Kern.Tests;

[Collection(SoakTestGroup.Name)]
[Trait("Category", "Soak")]
public sealed class RedisSoakTests
{
    [Fact]
    public async Task RateLimitStore_ConcurrentBurst_EnforcesExactPermitLimit()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string prefix = $"soakrl{Guid.NewGuid():N}";
        const int permitLimit = 50;
        const int concurrentRequests = 300;
        string partitionKey = $"soak-client-{Guid.NewGuid():N}";

        await using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(redisUrl);
        await using RedisRateLimitStore store = new(connection, TimeProvider.System, prefix);
        try
        {
            Task<RateLimitAcquireResult>[] calls = new Task<RateLimitAcquireResult>[concurrentRequests];
            for (int i = 0; i < concurrentRequests; i++)
            {
                calls[i] = store.TryAcquireFixedWindowAsync(
                    partitionKey,
                    permitLimit,
                    TimeSpan.FromMinutes(1),
                    permitCount: 1,
                    cancellationToken);
            }

            RateLimitAcquireResult[] results = await Task.WhenAll(calls);
            int acquired = results.Count(static r => r.Acquired);
            int rejected = results.Count(static r => !r.Acquired);

            Assert.Equal(permitLimit, acquired);
            Assert.Equal(concurrentRequests - permitLimit, rejected);

            SoakTestHarness.Log(string.Create(
                CultureInfo.InvariantCulture,
                $"[soak:redis-ratelimit] requests={concurrentRequests} limit={permitLimit} acquired={acquired} rejected={rejected}"));
        }
        finally
        {
            await DeletePrefixedKeysAsync(connection, $"{{{prefix}:rl}}:*");
        }
    }

    [Fact]
    public async Task RealtimeBackplane_MultiSubscriberPubSubFanout_DeliversEveryMessageToEverySubscriber()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string prefix = $"soakrt{Guid.NewGuid():N}";
        const int subscriberCount = 4;
        const int messageCount = 150;
        string channel = $"soak.{Guid.NewGuid():N}";

        await using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(redisUrl);
        RedisRealtimeBackplane[] nodes = new RedisRealtimeBackplane[subscriberCount];
        IAsyncDisposable[] subscriptions = new IAsyncDisposable[subscriberCount];
        ConcurrentDictionary<int, ConcurrentDictionary<int, byte>> received = new();

        try
        {
            for (int i = 0; i < subscriberCount; i++)
            {
                int nodeIndex = i;
                received[nodeIndex] = new ConcurrentDictionary<int, byte>();
                nodes[nodeIndex] = new RedisRealtimeBackplane(
                    connection,
                    prefix,
                    maxPayloadBytes: 4096,
                    NullLogger<RedisRealtimeBackplane>.Instance);

                subscriptions[nodeIndex] = await nodes[nodeIndex].SubscribeAsync(
                    (message, _) =>
                    {
                        if (message.Channel == channel && message.PayloadJson is not null)
                        {
                            using JsonDocument doc = JsonDocument.Parse(message.PayloadJson);
                            if (doc.RootElement.TryGetProperty("seq", out JsonElement seqProp))
                            {
                                received[nodeIndex].TryAdd(seqProp.GetInt32(), 0);
                            }
                        }

                        return ValueTask.CompletedTask;
                    },
                    cancellationToken);
            }

            Task[] publishes = new Task[messageCount];
            DateTimeOffset sentAt = TimeProvider.System.GetUtcNow();
            for (int seq = 0; seq < messageCount; seq++)
            {
                string payloadJson = JsonSerializer.Serialize(new { seq });
                RealtimeMessage message = new(channel, "soak.tick", payloadJson, sentAt);
                publishes[seq] = nodes[seq % subscriberCount].PublishAsync(message, cancellationToken);
            }

            await Task.WhenAll(publishes);

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            while (received.Values.Any(static map => map.Count < messageCount))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeoutCts.Token);
            }

            for (int i = 0; i < subscriberCount; i++)
            {
                Assert.Equal(messageCount, received[i].Count);
            }

            SoakTestHarness.Log(string.Create(
                CultureInfo.InvariantCulture,
                $"[soak:redis-realtime] subscribers={subscriberCount} messages={messageCount} totalDeliveries={subscriberCount * messageCount}"));
        }
        finally
        {
            foreach (IAsyncDisposable? subscription in subscriptions)
            {
                if (subscription is not null)
                {
                    await subscription.DisposeAsync();
                }
            }

            foreach (RedisRealtimeBackplane? node in nodes)
            {
                if (node is not null)
                {
                    await node.DisposeAsync();
                }
            }
        }
    }

    [Fact]
    public async Task CacheAndAuthSessionStores_ConcurrentContention_PreservesExactInvariants()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string prefix = $"soakca{Guid.NewGuid():N}";
        const int cacheOperations = 200;
        const int sessionCount = 80;
        const int authUsers = 4;

        await using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(redisUrl);
        KernCacheOptions cacheOptions = new();
        await using RedisCacheStore cacheStore = new(connection, cacheOptions, TimeProvider.System, prefix);
        await using RedisAuthSessionStore authStore = new(connection, TimeProvider.System, prefix);

        try
        {
            // Concurrent cache writes, reads, and selective removals across shared and distinct keys.
            DistributedCacheEntryOptions entryOptions = new()
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2),
            };

            List<Task> cacheTasks = new(cacheOperations * 2);
            for (int i = 0; i < cacheOperations; i++)
            {
                int index = i;
                string key = $"k:{index}";
                byte[] expected = Encoding.UTF8.GetBytes($"value-{index}");
                cacheTasks.Add(Task.Run(async () =>
                {
                    await cacheStore.SetAsync(key, expected, entryOptions, cancellationToken);
                    byte[]? fetched = await cacheStore.GetAsync(key, cancellationToken);
                    Assert.NotNull(fetched);
                    Assert.Equal(expected, fetched);
                    if (index % 4 == 0)
                    {
                        await cacheStore.RemoveAsync(key, cancellationToken);
                        Assert.Null(await cacheStore.GetAsync(key, cancellationToken));
                    }
                }, cancellationToken));
            }

            // Concurrent auth session creation, lookup, renewal, and per-user revocation.
            DateTimeOffset expiresAt = TimeProvider.System.GetUtcNow().AddMinutes(10);
            byte[] ticket = Encoding.UTF8.GetBytes("soak-ticket-payload");
            ConcurrentBag<(Guid Id, string Hash, string UserId)> created = [];

            List<Task> createTasks = new(sessionCount);
            for (int i = 0; i < sessionCount; i++)
            {
                int index = i;
                Guid sessionId = Guid.NewGuid();
                string keyHash = Convert.ToHexStringLower(Encoding.UTF8.GetBytes($"session-hash-{index:D4}-{Guid.NewGuid():N}"));
                string userId = $"user-{index % authUsers}";
                created.Add((sessionId, keyHash, userId));

                createTasks.Add(Task.Run(async () =>
                {
                    await authStore.CreateAsync(sessionId, keyHash, userId, ticket, expiresAt, cancellationToken);
                    Assert.NotNull(await authStore.GetActiveByKeyHashAsync(keyHash, cancellationToken));
                    Assert.True(await authStore.RenewByKeyHashAsync(keyHash, ticket, expiresAt.AddMinutes(5), cancellationToken));
                }, cancellationToken));
            }

            await Task.WhenAll([.. cacheTasks, .. createTasks]);

            // Revoke all sessions for half the users concurrently and verify exact survivor count.
            IReadOnlyList<Guid>[] revokedBatches = await Task.WhenAll(
                authStore.RevokeAllForUserAsync("user-0", cancellationToken),
                authStore.RevokeAllForUserAsync("user-1", cancellationToken));

            int expectedRevoked = created.Count(static s => s.UserId is "user-0" or "user-1");
            int actualRevoked = revokedBatches.Sum(static b => b.Count);
            Assert.Equal(expectedRevoked, actualRevoked);

            foreach ((_, string hash, string userId) in created)
            {
                var record = await authStore.GetActiveByKeyHashAsync(hash, cancellationToken);
                if (userId is "user-0" or "user-1")
                {
                    Assert.Null(record);
                }
                else
                {
                    Assert.NotNull(record);
                }
            }

            SoakTestHarness.Log(string.Create(
                CultureInfo.InvariantCulture,
                $"[soak:redis-cache-auth] cacheOps={cacheOperations} sessions={sessionCount} revoked={actualRevoked}"));
        }
        finally
        {
            await DeletePrefixedKeysAsync(connection, $"{{{prefix}:cache}}:*");
            await DeletePrefixedKeysAsync(connection, $"{{{prefix}:auth}}:*");
        }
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
            "KERN_TEST_REDIS_URL is not set; skipping Redis soak test.");
        return configured!;
    }
}
