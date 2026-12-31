using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Data;
using Kern.Data.Outbox;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Outbox;
using Kern.Jobs.Worker;
using Kern.Mail;
using Kern.Mail.Outbox;
using Kern.Mail.Transports;
using Kern.Playground.Data;
using Kern.Playground.Models;
using Kern.Realtime;
using Kern.Realtime.Outbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class TransactionalOutboxTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _relayOnceArgs = ["outbox:relay", "--once"];
    private static readonly string[] _statusArgs = ["outbox:status"];
    private static readonly string[] _statusBadArgs = ["outbox:status", "--bogus"];
    private static readonly string[] _relayOnceValueArgs = ["outbox:relay", "--once=true"];
    private static readonly string[] _relayUnknownArgs = ["outbox:relay", "--unknown"];

    [Fact]
    public async Task EfCoreTransactionRollback_LeavesZeroJobMailOrBroadcast_AndCommitProducesExactlyOneOfEach()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            MigrateAsync,
            ct);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using ServiceProvider services = BuildOutboxServices(
            database.ConnectionString,
            timeProvider,
            useClientClock: true);

        KernOutboxRelayService relay = services.GetRequiredService<KernOutboxRelayService>();
        IQueueDriver queueDriver = services.GetRequiredService<IQueueDriver>();
        InMemoryMailTransport mailTransport = services.GetRequiredService<InMemoryMailTransport>();
        IRealtimeBackplane realtime = services.GetRequiredService<IRealtimeBackplane>();
        IKernOutbox outbox = services.GetRequiredService<IKernOutbox>();
        KernJobRegistry registry = services.GetRequiredService<KernJobRegistry>();
        KernJobsOptions jobsOptions = services.GetRequiredService<KernJobsOptions>();
        KernMailOptions mailOptions = services.GetRequiredService<KernMailOptions>();
        KernQueueWorker worker = services.GetRequiredService<KernQueueWorker>();
        await queueDriver.EnsureSchemaAsync(ct);

        List<RealtimeMessage> publishedMessages = [];
        await using IAsyncDisposable subscription = await realtime.SubscribeAsync(
            (message, _) =>
            {
                publishedMessages.Add(message);
                return ValueTask.CompletedTask;
            },
            ct);

        // 1. Rollback leaves zero task, job, mail, or broadcast.
        await using (AsyncServiceScope rollbackScope = services.CreateAsyncScope())
        {
            PlaygroundDbContext db = rollbackScope.ServiceProvider.GetRequiredService<PlaygroundDbContext>();
            IExecutionStrategy strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(
                async token =>
                {
                    db.ChangeTracker.Clear();
                    await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);

                    TaskEntity entity = new()
                    {
                        Title = "Rolled back task",
                        Notes = "Must leave zero side effects",
                        Done = false,
                        CreatedAt = _fixedNow,
                    };
                    db.Tasks.Add(entity);
                    await db.SaveChangesAsync(token);

                    _ = await outbox.EnqueueJobAsync(new OutboxProbeJob(entity.Id), registry, jobsOptions, db, dedupKey: "rb:job", cancellationToken: token);
                    _ = await outbox.SendMailAsync(CreateProbeMail("rb@example.com"), mailOptions, db, dedupKey: "rb:mail", cancellationToken: token);
                    _ = await outbox.InvalidateAsync("tasks", db, dedupKey: "rb:rt", cancellationToken: token);

                    await tx.RollbackAsync(token);
                },
                ct);
        }

        OutboxRelayResult rollbackRelay = await relay.RelayBatchAsync(ct);
        Assert.Equal(0, rollbackRelay.Claimed);
        Assert.Equal(0, (await queueDriver.GetSizesAsync("default", ct)).Pending);
        Assert.Empty(mailTransport.SentMessages);
        Assert.Empty(publishedMessages);

        // 2. Commit produces exactly one job, one mail, and one broadcast.
        int committedTaskId;
        await using (AsyncServiceScope commitScope = services.CreateAsyncScope())
        {
            PlaygroundDbContext db = commitScope.ServiceProvider.GetRequiredService<PlaygroundDbContext>();
            IExecutionStrategy strategy = db.Database.CreateExecutionStrategy();
            committedTaskId = await strategy.ExecuteAsync(
                async token =>
                {
                    db.ChangeTracker.Clear();
                    await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);

                    TaskEntity entity = new()
                    {
                        Title = "Committed task",
                        Notes = "Must emit exactly one of each",
                        Done = false,
                        CreatedAt = _fixedNow,
                    };
                    db.Tasks.Add(entity);
                    await db.SaveChangesAsync(token);

                    _ = await outbox.EnqueueJobAsync(new OutboxProbeJob(entity.Id), registry, jobsOptions, db, dedupKey: "ok:job", cancellationToken: token);
                    _ = await outbox.SendMailAsync(CreateProbeMail("ok@example.com"), mailOptions, db, dedupKey: "ok:mail", cancellationToken: token);
                    _ = await outbox.InvalidateAsync("tasks", db, dedupKey: "ok:rt", cancellationToken: token);

                    await tx.CommitAsync(token);
                    return entity.Id;
                },
                ct);
        }

        OutboxRelayResult commitRelay = await relay.RelayBatchAsync(ct);
        Assert.Equal(3, commitRelay.Claimed);
        Assert.Equal(3, commitRelay.Dispatched);
        Assert.Equal(0, commitRelay.Retried);
        Assert.Equal(0, commitRelay.DeadLettered);

        Assert.Equal(2, (await queueDriver.GetSizesAsync("default", ct)).Pending); // OutboxProbeJob + SendMailJob
        RealtimeMessage published = Assert.Single(publishedMessages);
        Assert.Equal("tasks", published.Channel);
        Assert.Equal("invalidate", published.Event);

        int processed = await worker.ProcessOnceAsync(cancellationToken: ct);
        Assert.Equal(2, processed);

        OutboxProbeLog probeLog = services.GetRequiredService<OutboxProbeLog>();
        Assert.Equal([committedTaskId], probeLog.HandledTaskIds);
        KernMailMessage sentMail = Assert.Single(mailTransport.SentMessages);
        Assert.Equal("ok@example.com", sentMail.To[0].Address);
    }

    [Fact]
    public async Task CrashedRelayWorkerMidFlight_SurvivingWorkerReclaimsAndDeliversExactlyOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PostgresOutboxStore store = new(database.ConnectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(ct);

        FlakyCrashHandler handler = new();
        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<IOutboxStore>(store);
        services.AddSingleton(new KernOutboxOptions { LeaseDuration = TimeSpan.FromSeconds(10), EnableBackgroundRelay = false });
        services.AddSingleton<IOutboxHandler>(handler);
        services.AddLogging();
        services.AddSingleton<KernOutboxRelayService>();
        await using ServiceProvider provider = services.BuildServiceProvider();

        _ = await store.InsertAsync(
            new OutboxEnqueueRequest("probe", """{"value":42}""", DedupKey: "crash-test-1"),
            transaction: null,
            ct);

        // Worker 1 claims and crashes (cancels mid-flight) before calling AckAsync.
        KernOutboxRelayService crashedWorker = new(
            store,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new KernOutboxOptions { LeaseDuration = TimeSpan.FromSeconds(10), EnableBackgroundRelay = false },
            timeProvider,
            NullLogger<KernOutboxRelayService>.Instance);

        using CancellationTokenSource crashCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handler.OnDispatch = async _ =>
        {
            await crashCts.CancelAsync();
            throw new OperationCanceledException(crashCts.Token);
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => crashedWorker.RelayBatchAsync(crashCts.Token));

        // Before lease expires, surviving worker sees zero claimable messages.
        KernOutboxRelayService survivingWorker = new(
            store,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new KernOutboxOptions { LeaseDuration = TimeSpan.FromSeconds(10), EnableBackgroundRelay = false },
            timeProvider,
            NullLogger<KernOutboxRelayService>.Instance);

        Assert.Equal(0, (await survivingWorker.RelayBatchAsync(ct)).Claimed);

        // After lease expires, surviving worker reclaims and delivers.
        timeProvider.Advance(TimeSpan.FromSeconds(11));
        handler.OnDispatch = null;
        OutboxRelayResult recovered = await survivingWorker.RelayBatchAsync(ct);

        Assert.Equal(1, recovered.Claimed);
        Assert.Equal(1, recovered.Dispatched);
        Assert.Equal(1, handler.DeliveredCount);
        Assert.Equal(new OutboxStats(0, 0, 0, 1, 0), await store.GetStatsAsync(ct));
    }

    [Fact]
    public async Task PostgresQueueDriver_PushWithTransaction_CommitsAndRollsBackAtomically()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PostgresQueueDriver driver = new(database.ConnectionString, timeProvider, useClientClock: true);
        await driver.EnsureSchemaAsync(ct);

        await using NpgsqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(ct);

        await using (NpgsqlTransaction rollbackTx = await connection.BeginTransactionAsync(ct))
        {
            QueueEnqueueResult pushed = await driver.PushAsync(
                new QueueEnqueueItem("default", "probe", """{"tx":"rollback"}""", 3, TimeSpan.Zero, "direct-tx-1"),
                rollbackTx,
                ct);
            Assert.True(pushed.Enqueued);
            await rollbackTx.RollbackAsync(ct);
        }

        Assert.Equal(0, (await driver.GetSizesAsync("default", ct)).Pending);

        await using (NpgsqlTransaction commitTx = await connection.BeginTransactionAsync(ct))
        {
            QueueEnqueueResult pushed = await driver.PushAsync(
                new QueueEnqueueItem("default", "probe", """{"tx":"commit"}""", 3, TimeSpan.Zero, "direct-tx-1"),
                commitTx,
                ct);
            Assert.True(pushed.Enqueued);
            await commitTx.CommitAsync(ct);
        }

        Assert.Equal(1, (await driver.GetSizesAsync("default", ct)).Pending);
    }

    [Fact]
    public async Task RelayTelemetryAndCliCommands_RedactPayloadsAndRefuseUnknownFlags()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string secretPayload = """{"email":"secret-user@example.com","token":"sk_live_SUPER_SECRET_123"}""";
        const string secretException = "SMTP rejected secret-user@example.com with sk_live_SUPER_SECRET_123";

        ConcurrentQueue<Activity> activities = new();
        ConcurrentQueue<(string Name, KeyValuePair<string, object?>[] Tags)> measurements = new();

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => source.Name == KernDiagnostics.OutboxName,
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == KernDiagnostics.OutboxName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            measurements.Enqueue((instrument.Name, tags.ToArray()));
        });
        meterListener.Start();

        InMemoryOutboxStore sharedStore = new(TimeProvider.System, new KernOutboxOptions { MaxAttempts = 1 });
        _ = await sharedStore.InsertAsync(
            new OutboxEnqueueRequest("secret-kind", secretPayload, DedupKey: "sk_live_DEDUP_SECRET", MaxAttempts: 1),
            transaction: null,
            ct);

        KernOptions CreateCliOptions(TestConsole cliConsole) => new()
        {
            AppName = "Outbox Redaction Test",
            EnableStaticAssets = false,
            Console = cliConsole,
            ConfigureServices = services =>
            {
                services.AddSingleton(sharedStore);
                services.AddSingleton<IOutboxStore>(sharedStore);
                services.AddSingleton<IOutboxHandler>(new AlwaysThrowingHandler(secretException));
            },
            Packages =
            {
                new KernOutboxPackage(static outbox =>
                {
                    outbox.EnableBackgroundRelay = false;
                    outbox.MaxAttempts = 1;
                }),
            },
        };

        // Note: AddKernOutbox replaces IOutboxStore registration when PostgresConnectionString is null,
        // so register the pre-seeded store via direct service provider check after ConfigureServices order.
        await using (ServiceProvider relayProvider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(TimeProvider.System)
            .AddSingleton(new KernOutboxOptions { EnableBackgroundRelay = false, MaxAttempts = 1 })
            .AddSingleton<IOutboxStore>(sharedStore)
            .AddSingleton<IOutboxHandler>(new AlwaysThrowingHandler(secretException))
            .AddSingleton<KernOutboxRelayService>()
            .BuildServiceProvider())
        {
            OutboxRelayResult relayResult = await relayProvider.GetRequiredService<KernOutboxRelayService>().RelayBatchAsync(ct);
            Assert.Equal(1, relayResult.DeadLettered);
        }

        using TestConsole statusConsole = new();
        Assert.Equal(0, await KernApp.RunAsync(_statusArgs, CreateCliOptions(statusConsole), ct));
        Assert.Equal(0, await KernApp.RunAsync(_relayOnceArgs, CreateCliOptions(statusConsole), ct));
        Assert.Equal(1, await KernApp.RunAsync(_statusBadArgs, CreateCliOptions(statusConsole), ct));
        Assert.Equal(1, await KernApp.RunAsync(_relayOnceValueArgs, CreateCliOptions(statusConsole), ct));
        Assert.Equal(1, await KernApp.RunAsync(_relayUnknownArgs, CreateCliOptions(statusConsole), ct));

        string cliOutput = statusConsole.Output;
        Assert.DoesNotContain("SUPER_SECRET", cliOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-user@example.com", cliOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("DEDUP_SECRET", cliOutput, StringComparison.Ordinal);
        Assert.Contains("Relayed outbox batch:", cliOutput, StringComparison.Ordinal);

        Activity activity = Assert.Single(activities);
        Assert.Equal("secret-kind", activity.GetTagItem("kern.outbox.kind"));
        Assert.Equal("dead_letter", activity.GetTagItem("kern.outbox.outcome"));
        foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
        {
            Assert.DoesNotContain("SUPER_SECRET", tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-user@example.com", tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }

        Assert.NotEmpty(measurements);
        foreach ((_, KeyValuePair<string, object?>[] tags) in measurements)
        {
            Assert.All(tags, static tag => Assert.True(tag.Key is "kern.outbox.kind" or "kern.outbox.outcome"));
        }
    }

    [Fact]
    public void StartupValidation_CollectsAllOutboxProblemsAtOnce()
    {
        KernOutboxOptions options = new()
        {
            PostgresConnectionString = " ",
            BatchSize = 0,
            PollInterval = TimeSpan.Zero,
            LeaseDuration = TimeSpan.Zero,
            MaxAttempts = 0,
            BaseRetryDelay = TimeSpan.Zero,
            MaxRetryDelay = TimeSpan.FromMilliseconds(-1),
            PruneDispatchedAfter = TimeSpan.Zero,
            MaxKindLength = 0,
            MaxDedupKeyLength = 0,
            MaxPayloadBytes = 10,
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernOutboxValidator.Validate(options));
        Assert.True(ex.Errors.Count >= 10);
    }

    [Fact]
    public async Task Playground_PostApiTasks_CommitsThroughTransactionalOutbox()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new CreateTaskRequest { Title = "Verify atomic outbox", Notes = "Playground test" },
            ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        IOutboxStore outboxStore = factory.Services.GetRequiredService<IOutboxStore>();
        OutboxStats stats = await outboxStore.GetStatsAsync(ct);
        Assert.True(stats.Dispatched >= 3);
        Assert.Equal(0, stats.DeadLettered);
    }

    [Fact]
    public async Task OutboxRelay_InMemoryThroughput_ProcessesBatchQuickly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int count = 500;

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddKernOutbox(static o =>
        {
            o.EnableBackgroundRelay = false;
            o.BatchSize = 100;
        });
        services.AddSingleton<IOutboxHandler, NoOpHandler>();
        services.AddLogging();
        await using ServiceProvider provider = services.BuildServiceProvider();

        IKernOutbox outbox = provider.GetRequiredService<IKernOutbox>();
        KernOutboxRelayService relay = provider.GetRequiredService<KernOutboxRelayService>();

        for (int i = 0; i < count; i++)
        {
            _ = await outbox.EnqueueAsync("noop", $$"""{"i":{{i}}}""", cancellationToken: ct);
        }

        int totalDispatched = 0;
        long started = Stopwatch.GetTimestamp();
        while (totalDispatched < count)
        {
            OutboxRelayResult batch = await relay.RelayBatchAsync(ct);
            Assert.True(batch.Claimed > 0);
            totalDispatched += batch.Dispatched;
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        Assert.Equal(count, totalDispatched);
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"Relay took {elapsed.TotalMilliseconds:F1}ms for {count} messages.");
    }

    private static ServiceProvider BuildOutboxServices(string connectionString, TimeProvider timeProvider, bool useClientClock)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(timeProvider);
        services.AddSingleton<OutboxProbeLog>();
        services.AddKernPostgres<PlaygroundDbContext>(pg => pg.ConnectionString = connectionString);
        services.AddKernOutbox(outbox =>
        {
            outbox.PostgresConnectionString = connectionString;
            outbox.UseClientClock = useClientClock;
            outbox.EnableBackgroundRelay = false;
        });
        services.AddKernJobs(jobs =>
        {
            jobs.PostgresConnectionString = connectionString;
            jobs.UseClientClock = useClientClock;
            jobs.RegisterJob<OutboxProbeJob, OutboxProbeHandler>(name: "outbox.probe");
            jobs.RegisterJob<SendMailJob, SendMailJobHandler>(name: SendMailJobHandler.JobName);
        });
        services.AddKernMail(static mail =>
        {
            mail.DefaultFrom = new KernMailAddress("noreply@example.com", "Kern Test");
        });
        services.AddKernRealtime(static rt =>
        {
            rt.AddPublicChannel("tasks");
        });
        return services.BuildServiceProvider();
    }

    private static KernMailMessage CreateProbeMail(string to) => new()
    {
        To = [new KernMailAddress(to)],
        Subject = "Outbox test",
        TextBody = "Hello from outbox",
    };

    private static async Task MigrateAsync(string connectionString, CancellationToken cancellationToken)
    {
        DbContextOptions<PlaygroundDbContext> options = new DbContextOptionsBuilder<PlaygroundDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        await using PlaygroundDbContext db = new(options);
        await db.Database.MigrateAsync(cancellationToken);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed record OutboxProbeJob(int TaskId) : IKernJob;

    private sealed class OutboxProbeLog
    {
        private readonly Lock _gate = new();
        private readonly List<int> _ids = [];

        public IReadOnlyList<int> HandledTaskIds
        {
            get
            {
                lock (_gate)
                {
                    return [.. _ids];
                }
            }
        }

        public void Record(int taskId)
        {
            lock (_gate)
            {
                _ids.Add(taskId);
            }
        }
    }

    private sealed class OutboxProbeHandler(OutboxProbeLog log) : IKernJobHandler<OutboxProbeJob>
    {
        public Task HandleAsync(OutboxProbeJob job, CancellationToken cancellationToken)
        {
            log.Record(job.TaskId);
            return Task.CompletedTask;
        }
    }

    private sealed class FlakyCrashHandler : IOutboxHandler
    {
        private int _delivered;

        public string Kind => "probe";

        public Func<OutboxMessage, Task>? OnDispatch { get; set; }

        public int DeliveredCount => Volatile.Read(ref _delivered);

        public Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            if (OnDispatch is { } hook)
            {
                return hook(message);
            }

            Interlocked.Increment(ref _delivered);
            return Task.CompletedTask;
        }
    }

    private sealed class AlwaysThrowingHandler(string message) : IOutboxHandler
    {
        public string Kind => "secret-kind";

        public Task DispatchAsync(OutboxMessage outboxMessage, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(message);
    }

    private sealed class NoOpHandler : IOutboxHandler
    {
        public string Kind => "noop";

        public Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
