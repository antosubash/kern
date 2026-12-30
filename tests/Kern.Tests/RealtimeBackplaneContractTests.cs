using System.Globalization;
using System.Threading.Channels;
using Kern.Data.Testing;
using Kern.Realtime;
using Kern.Realtime.Drivers;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Kern.Tests;

public sealed class RealtimeBackplaneContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _deliveryTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _reconnectTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("in-memory")]
    [InlineData("postgres")]
    [InlineData("redis")]
    public async Task PublishAndSubscribe_RoundTripsEnvelope(string driver)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using BackplaneFixture fixture = await BackplaneFixture.CreateAsync(driver, cancellationToken: cancellationToken);

        Channel<RealtimeMessage> received = Channel.CreateUnbounded<RealtimeMessage>();
        await using IAsyncDisposable subscription = await fixture.Backplane.SubscribeAsync(
            (message, _) =>
            {
                received.Writer.TryWrite(message);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        RealtimeMessage expected = new(
            Channel: "tasks:42",
            Event: "task.updated",
            PayloadJson: "{\"id\":42,\"status\":\"running\"}",
            SentAt: _fixedNow);

        await fixture.Backplane.PublishAsync(expected, cancellationToken);

        RealtimeMessage actual = await ReadWithTimeoutAsync(received.Reader, _deliveryTimeout, cancellationToken);
        Assert.Equal(expected.Channel, actual.Channel);
        Assert.Equal(expected.Event, actual.Event);
        Assert.Equal(expected.PayloadJson, actual.PayloadJson);
        Assert.Equal(expected.SentAt, actual.SentAt);
    }

    [Theory]
    [InlineData("in-memory")]
    [InlineData("postgres")]
    [InlineData("redis")]
    public async Task Publish_FansOutToMultipleSubscribers_AndUnsubscribeStopsDelivery(string driver)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using BackplaneFixture fixture = await BackplaneFixture.CreateAsync(driver, cancellationToken: cancellationToken);

        Channel<RealtimeMessage> sub1Channel = Channel.CreateUnbounded<RealtimeMessage>();
        Channel<RealtimeMessage> sub2Channel = Channel.CreateUnbounded<RealtimeMessage>();

        IAsyncDisposable sub1 = await fixture.Backplane.SubscribeAsync(
            (message, _) =>
            {
                sub1Channel.Writer.TryWrite(message);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        try
        {
            await using IAsyncDisposable sub2 = await fixture.Backplane.SubscribeAsync(
                (message, _) =>
                {
                    sub2Channel.Writer.TryWrite(message);
                    return ValueTask.CompletedTask;
                },
                cancellationToken);

            RealtimeMessage first = new(
                Channel: "workflows:run-1",
                Event: "step.started",
                PayloadJson: "{\"seq\":1}",
                SentAt: _fixedNow);

            await fixture.Backplane.PublishAsync(first, cancellationToken);

            RealtimeMessage firstOnSub1 = await ReadWithTimeoutAsync(sub1Channel.Reader, _deliveryTimeout, cancellationToken);
            RealtimeMessage firstOnSub2 = await ReadWithTimeoutAsync(sub2Channel.Reader, _deliveryTimeout, cancellationToken);
            Assert.Equal(first, firstOnSub1);
            Assert.Equal(first, firstOnSub2);

            await sub1.DisposeAsync();

            RealtimeMessage second = new(
                Channel: "workflows:run-1",
                Event: "step.completed",
                PayloadJson: "{\"seq\":2}",
                SentAt: _fixedNow.AddSeconds(1));

            await fixture.Backplane.PublishAsync(second, cancellationToken);

            RealtimeMessage secondOnSub2 = await ReadWithTimeoutAsync(sub2Channel.Reader, _deliveryTimeout, cancellationToken);
            Assert.Equal(second, secondOnSub2);

            // Brief settle window so any stray post-unsubscribe delivery would surface.
            await Task.Delay(100, cancellationToken);
            Assert.False(sub1Channel.Reader.TryRead(out _));
        }
        finally
        {
            await sub1.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("in-memory")]
    [InlineData("postgres")]
    [InlineData("redis")]
    public async Task Publish_RejectsInvalidChannelEventAndOversizedPayload(string driver)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernRealtimeOptions options = new()
        {
            MaxPayloadBytes = 512,
        };

        await using BackplaneFixture fixture = await BackplaneFixture.CreateAsync(driver, options, cancellationToken);

        string[] badChannels = ["", "Bad Channel", "tasks::1", "tasks:"];
        foreach (string badChannel in badChannels)
        {
            RealtimeMessage message = new(badChannel, "task.updated", "{}", _fixedNow);
            _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await fixture.Backplane.PublishAsync(message, cancellationToken));
        }

        string[] badEvents = ["", "Bad Event"];
        foreach (string badEvent in badEvents)
        {
            RealtimeMessage message = new("tasks:1", badEvent, "{}", _fixedNow);
            _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await fixture.Backplane.PublishAsync(message, cancellationToken));
        }

        string oversizedJson = $"{{\"data\":\"{new string('a', options.MaxPayloadBytes + 1)}\"}}";
        RealtimeMessage oversizedMessage = new("tasks:1", "task.updated", oversizedJson, _fixedNow);
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await fixture.Backplane.PublishAsync(oversizedMessage, cancellationToken));
    }

    [Fact]
    public async Task Postgres_CrossInstanceFanout_DeliversAcrossBackplanes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        KernRealtimeOptions options = new()
        {
            PostgresChannel = "kern_realtime_fanout",
            ReconnectMin = TimeSpan.FromMilliseconds(50),
            ReconnectMax = TimeSpan.FromMilliseconds(250),
        };

        await using PostgresRealtimeBackplane nodeA = new(
            database.ConnectionString,
            options,
            TimeProvider.System,
            NullLogger<PostgresRealtimeBackplane>.Instance);

        await using PostgresRealtimeBackplane nodeB = new(
            database.ConnectionString,
            options,
            TimeProvider.System,
            NullLogger<PostgresRealtimeBackplane>.Instance);

        Channel<RealtimeMessage> nodeBReceived = Channel.CreateUnbounded<RealtimeMessage>();
        await using IAsyncDisposable subscription = await nodeB.SubscribeAsync(
            (message, _) =>
            {
                nodeBReceived.Writer.TryWrite(message);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        RealtimeMessage expected = new(
            Channel: "org:acme:tasks:99",
            Event: "task.created",
            PayloadJson: "{\"origin\":\"node-a\"}",
            SentAt: _fixedNow);

        await nodeA.PublishAsync(expected, cancellationToken);

        RealtimeMessage actual = await ReadWithTimeoutAsync(nodeBReceived.Reader, _deliveryTimeout, cancellationToken);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Postgres_ListenConnectionSever_ReconnectsAndDelivers()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string adminConnectionString = GetAdminConnectionString();

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            adminConnectionString,
            cancellationToken: cancellationToken);

        KernRealtimeOptions options = new()
        {
            PostgresChannel = "kern_realtime_reconnect",
            ReconnectMin = TimeSpan.FromMilliseconds(50),
            ReconnectMax = TimeSpan.FromMilliseconds(250),
        };

        await using PostgresRealtimeBackplane backplane = new(
            database.ConnectionString,
            options,
            TimeProvider.System,
            NullLogger<PostgresRealtimeBackplane>.Instance);

        Channel<RealtimeMessage> received = Channel.CreateUnbounded<RealtimeMessage>();
        await using IAsyncDisposable subscription = await backplane.SubscribeAsync(
            (message, _) =>
            {
                received.Writer.TryWrite(message);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        RealtimeMessage baseline = new("tasks:reconnect", "before.sever", "{\"step\":0}", _fixedNow);
        await backplane.PublishAsync(baseline, cancellationToken);
        Assert.Equal(baseline, await ReadWithTimeoutAsync(received.Reader, _deliveryTimeout, cancellationToken));

        int terminatedCount = await TerminateDatabaseBackendsAsync(
            adminConnectionString,
            database.DatabaseName,
            cancellationToken);
        Assert.True(terminatedCount > 0, "Expected at least one active backend connection to be terminated.");

        RealtimeMessage? reconnectedMessage = null;
        using CancellationTokenSource deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(_reconnectTimeout);

        int attempt = 0;
        while (!deadlineCts.IsCancellationRequested && reconnectedMessage is null)
        {
            attempt++;
            RealtimeMessage probe = new(
                "tasks:reconnect",
                "after.sever",
                $"{{\"attempt\":{attempt.ToString(CultureInfo.InvariantCulture)}}}",
                _fixedNow.AddSeconds(attempt));

            try
            {
                await backplane.PublishAsync(probe, deadlineCts.Token);
            }
            catch (NpgsqlException)
            {
                // Pooled writer connection may also have been terminated; retry with a fresh connection.
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }

            using CancellationTokenSource readWaitCts = CancellationTokenSource.CreateLinkedTokenSource(deadlineCts.Token);
            readWaitCts.CancelAfter(TimeSpan.FromMilliseconds(200));

            try
            {
                while (true)
                {
                    RealtimeMessage candidate = await received.Reader.ReadAsync(readWaitCts.Token);
                    if (string.Equals(candidate.Event, "after.sever", StringComparison.Ordinal))
                    {
                        reconnectedMessage = candidate;
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Listener may still be backing off before re-subscribing; retry until deadline.
            }
        }

        Assert.NotNull(reconnectedMessage);
        Assert.Equal("tasks:reconnect", reconnectedMessage.Channel);
        Assert.Equal("after.sever", reconnectedMessage.Event);
    }

    private static async Task<int> TerminateDatabaseBackendsAsync(
        string adminConnectionString,
        string databaseName,
        CancellationToken cancellationToken)
    {
        string nonPooledAdminConnectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Pooling = false,
        }.ConnectionString;

        await using NpgsqlConnection adminConnection = new(nonPooledAdminConnectionString);
        await adminConnection.OpenAsync(cancellationToken);

        await using NpgsqlCommand command = new(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @dbName AND pid <> pg_backend_pid();",
            adminConnection);
        command.Parameters.AddWithValue("dbName", databaseName);

        int terminatedCount = 0;
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.GetBoolean(0))
            {
                terminatedCount++;
            }
        }

        return terminatedCount;
    }

    private static async Task<RealtimeMessage> ReadWithTimeoutAsync(
        ChannelReader<RealtimeMessage> reader,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        return await reader.ReadAsync(timeoutCts.Token);
    }

    [Fact]
    public async Task Redis_CrossInstanceFanout_DeliversAcrossBackplanes()
    {
        string redisConnectionString = GetRedisConnectionStringOrSkip();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string keyPrefix = $"t{Guid.NewGuid():N}";

        await using RedisRealtimeBackplane nodeA = new(
            redisConnectionString,
            keyPrefix,
            maxPayloadBytes: 7_000,
            NullLogger<RedisRealtimeBackplane>.Instance);

        await using RedisRealtimeBackplane nodeB = new(
            redisConnectionString,
            keyPrefix,
            maxPayloadBytes: 7_000,
            NullLogger<RedisRealtimeBackplane>.Instance);

        Channel<RealtimeMessage> nodeBReceived = Channel.CreateUnbounded<RealtimeMessage>();
        await using IAsyncDisposable subscription = await nodeB.SubscribeAsync(
            (message, _) =>
            {
                nodeBReceived.Writer.TryWrite(message);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        RealtimeMessage expected = new(
            Channel: "org:acme:tasks:99",
            Event: "task.created",
            PayloadJson: "{\"origin\":\"redis-node-a\"}",
            SentAt: _fixedNow);

        await nodeA.PublishAsync(expected, cancellationToken);

        RealtimeMessage actual = await ReadWithTimeoutAsync(nodeBReceived.Reader, _deliveryTimeout, cancellationToken);
        Assert.Equal(expected, actual);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private static string GetRedisConnectionStringOrSkip()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(configured),
            "KERN_TEST_REDIS_URL is not set; skipping Redis realtime backplane contract test.");
        return configured!;
    }

    private sealed class BackplaneFixture : IAsyncDisposable
    {
        private readonly KernPostgresTestDatabase? _database;
        private readonly IAsyncDisposable _disposableBackplane;

        private BackplaneFixture(
            IRealtimeBackplane backplane,
            IAsyncDisposable disposableBackplane,
            KernPostgresTestDatabase? database)
        {
            Backplane = backplane;
            _disposableBackplane = disposableBackplane;
            _database = database;
        }

        public IRealtimeBackplane Backplane { get; }

        public static async Task<BackplaneFixture> CreateAsync(
            string driver,
            KernRealtimeOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            KernRealtimeOptions effectiveOptions = options ?? new KernRealtimeOptions();

            if (string.Equals(driver, "in-memory", StringComparison.Ordinal))
            {
                InMemoryRealtimeBackplane inMemory = new(effectiveOptions);
                return new BackplaneFixture(inMemory, inMemory, null);
            }

            if (string.Equals(driver, "postgres", StringComparison.Ordinal))
            {
                KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                    GetAdminConnectionString(),
                    cancellationToken: cancellationToken);

                try
                {
                    PostgresRealtimeBackplane postgres = new(
                        database.ConnectionString,
                        effectiveOptions,
                        TimeProvider.System,
                        NullLogger<PostgresRealtimeBackplane>.Instance);

                    return new BackplaneFixture(postgres, postgres, database);
                }
                catch
                {
                    await database.DisposeAsync();
                    throw;
                }
            }

            if (string.Equals(driver, "redis", StringComparison.Ordinal))
            {
                string redisConnectionString = GetRedisConnectionStringOrSkip();
                RedisRealtimeBackplane redis = new(
                    redisConnectionString,
                    $"t{Guid.NewGuid():N}",
                    effectiveOptions.MaxPayloadBytes,
                    NullLogger<RedisRealtimeBackplane>.Instance);

                return new BackplaneFixture(redis, redis, null);
            }

            throw new ArgumentException($"Unknown realtime backplane driver '{driver}'.", nameof(driver));
        }

        public async ValueTask DisposeAsync()
        {
            await _disposableBackplane.DisposeAsync();

            if (_database is not null)
            {
                await _database.DisposeAsync();
            }
        }
    }
}
