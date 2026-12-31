using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Cli;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Core.Events;
using Kern.Data.Events;
using Kern.Data.Outbox;
using Kern.Jobs;
using Kern.Jobs.Events;
using Kern.Playground;
using Kern.Playground.Events;
using Kern.Playground.Jobs;
using Kern.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class DomainEventsTests
{
    [Fact]
    public async Task Dispatcher_ExecutesPackageBeforeAppListenersAndSupportsPolymorphicInterfaces()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string> trace = [];

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureServices = services => services.AddSingleton(trace),
        };
        options.Packages.Add(new TestEventContributorPackage());
        options.Packages.Add(new KernEventsPackage(static events =>
        {
            events.Listen<IAuditableTestEvent, AuditInterfaceListener>();
            events.Listen<OrderPlacedTestEvent, AppOrderListener>();
            events.Listen<OrderPlacedTestEvent>(
                static (sp, ev, _) =>
                {
                    sp.GetRequiredService<List<string>>().Add($"delegate:{ev.OrderId}");
                    return Task.CompletedTask;
                },
                name: "InlineOrderDelegate");
        }));

        await using var app = KernApp.Build([], options);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        IKernEventDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<IKernEventDispatcher>();

        Assert.True(dispatcher.HasListeners<OrderPlacedTestEvent>());
        Assert.False(dispatcher.HasListeners<UnlistenedTestEvent>());

        await dispatcher.DispatchAsync(new OrderPlacedTestEvent(42, 1500), ct);

        Assert.Equal(
            [
                "package:42",
                "audit:order:42",
                "app:42",
                "delegate:42",
            ],
            trace);
    }

    [Fact]
    public async Task Dispatcher_FailsFastOnListenerErrorAndEmitsRedactedDiagnostics()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string> trace = [];
        List<Activity> activities = [];

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => string.Equals(source.Name, KernDiagnostics.EventsName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Add(activity),
        };
        ActivitySource.AddActivityListener(activityListener);

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureServices = services => services.AddSingleton(trace),
        };
        options.Packages.Add(new KernEventsPackage(static events =>
        {
            events.Listen<OrderPlacedTestEvent>(
                static (_, _, _) => throw new InvalidOperationException("super-secret-payload-value"),
                name: "FailingListener");
            events.Listen<OrderPlacedTestEvent>(
                static (sp, _, _) =>
                {
                    sp.GetRequiredService<List<string>>().Add("should-not-run");
                    return Task.CompletedTask;
                },
                name: "SecondListener");
        }));

        await using var app = KernApp.Build([], options);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        IKernEventDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<IKernEventDispatcher>();

        _ = await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispatcher.DispatchAsync(new OrderPlacedTestEvent(99, 500), ct));

        Assert.Empty(trace);
        Activity? recorded = activities.FirstOrDefault(a => string.Equals(a.OperationName, "kern.events.dispatch", StringComparison.Ordinal));
        Assert.NotNull(recorded);
        Assert.Equal("error", recorded.GetTagItem("kern.event.outcome"));
        Assert.DoesNotContain("super-secret-payload-value", recorded.StatusDescription ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListenQueued_DispatchesToQueueAndRespectsShouldQueuePredicate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string> handled = [];

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureServices = services => services.AddSingleton(handled),
            Register = static app =>
            {
                app.ListenQueued<OrderPlacedTestEvent, ReceiptTestJob, ReceiptTestJobHandler>(
                    map: static ev => new ReceiptTestJob(ev.OrderId),
                    jobName: "test.receipt",
                    configureDispatch: static d => d.Queue = "emails",
                    shouldQueue: static ev => ev.TotalCents >= 1000);
            },
        };
        options.Packages.Add(new KernJobsPackage(static jobs => jobs.EnableEmbeddedWorker = false));
        options.Packages.Add(new KernEventsPackage());

        await using var app = KernApp.Build([], options);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        IKernEventDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<IKernEventDispatcher>();

        // Below threshold: skipped by shouldQueue.
        await dispatcher.DispatchAsync(new OrderPlacedTestEvent(1, 500), ct);

        // Above threshold: enqueued to "emails".
        await dispatcher.DispatchAsync(new OrderPlacedTestEvent(2, 2500), ct);

        IQueueDriver driver = app.Services.GetRequiredService<IQueueDriver>();
        QueueSizes sizes = await driver.GetSizesAsync("emails", ct);
        Assert.Equal(1, sizes.Pending);

        Kern.Jobs.Worker.KernQueueWorker worker = app.Services.GetRequiredService<Kern.Jobs.Worker.KernQueueWorker>();
        int processed = await worker.ProcessOnceAsync("emails", ct);
        Assert.Equal(1, processed);
        Assert.Equal(["receipt:2"], handled);
    }

    [Fact]
    public async Task EventListCommand_PrintsTableJsonAndRejectsUnknownOptions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            Register = static app =>
            {
                app.ListenQueued<OrderPlacedTestEvent, ReceiptTestJob, ReceiptTestJobHandler>(
                    map: static ev => new ReceiptTestJob(ev.OrderId),
                    jobName: "test.receipt",
                    configureDispatch: static d => d.Queue = "emails");
            },
        };
        options.Packages.Add(new KernJobsPackage(static jobs => jobs.EnableEmbeddedWorker = false));
        options.Packages.Add(new KernEventsPackage(static events =>
        {
            events.Listen<OrderPlacedTestEvent, AppOrderListener>();
        }));

        await using var app = KernApp.Build([], options);

        // --json output
        TestConsole jsonConsole = new();
        EventListCommand command = new();
        int jsonExit = await command.ExecuteAsync(
            new KernCommandContext(app, ["--json"], jsonConsole, [command], TimeProvider.System, options),
            ct);
        Assert.Equal(0, jsonExit);
        using JsonDocument doc = JsonDocument.Parse(jsonConsole.Output);
        Assert.Equal(2, doc.RootElement.GetArrayLength());

        // --event filter
        TestConsole filterConsole = new();
        int filterExit = await command.ExecuteAsync(
            new KernCommandContext(app, ["--event=OrderPlacedTestEvent", "--json"], filterConsole, [command], TimeProvider.System, options),
            ct);
        Assert.Equal(0, filterExit);
        using JsonDocument filteredDoc = JsonDocument.Parse(filterConsole.Output);
        Assert.Equal(2, filteredDoc.RootElement.GetArrayLength());

        // Unknown flag fails closed (Rule 11)
        TestConsole badConsole = new();
        int badExit = await command.ExecuteAsync(
            new KernCommandContext(app, ["--bogus"], badConsole, [command], TimeProvider.System, options),
            ct);
        Assert.Equal(1, badExit);
        Assert.Contains("Unknown option", badConsole.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupValidation_RejectsContributorWithoutKernEventsPackageAndBlankQueueName()
    {
        KernOptions missingPackageOptions = new()
        {
            EnableStaticAssets = false,
            Register = static app => app.Events(static events => events.Listen<OrderPlacedTestEvent, AppOrderListener>()),
        };

        KernStartupException missingEx = Assert.Throws<KernStartupException>(() => KernApp.Build([], missingPackageOptions));
        Assert.Contains(missingEx.Errors, static e => e.Contains("KernEventsPackage", StringComparison.Ordinal));

        KernEventsOptions invalidOptions = new();
        invalidOptions.AddDescriptor(new KernEventListenerDescriptor(
            typeof(OrderPlacedTestEvent),
            "OrderPlacedTestEvent",
            typeof(ReceiptTestJob),
            "ReceiptTestJob",
            KernEventListenerMode.Queued,
            KernEventListenerSource.Application,
            static (_, _, _) => Task.CompletedTask,
            queueName: "   "));

        Assert.Throws<KernStartupException>(() => KernEventsValidator.Validate(invalidOptions));
    }

    [Fact]
    public async Task KernTestApp_PlaygroundTaskCreationDispatchesEventAndSupportsSelectiveFaking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);
        using HttpClient client = app.CreateClient();

        // By default, real listeners run AND events are recorded.
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/tasks", UriKind.Relative),
            new { title = "Ship domain events", notes = "Sync + queued listeners" },
            ct);

        TaskCreatedEvent dispatched = app.Events.AssertDispatched<TaskCreatedEvent>(e => e.Title == "Ship domain events");
        app.Events.AssertDispatchedTimes<TaskCreatedEvent>(1);
        app.Jobs.AssertQueued<AuditTaskCreatedJob>(j => j.TaskId == dispatched.TaskId && j.Title == "Ship domain events");

        // Selective faking suppresses listeners while still recording events.
        app.Events.Clear();
        app.Events.FakeOnly(typeof(TaskCreatedEvent));

        int jobsBefore = app.Jobs.QueuedItems.Count;
        using HttpResponseMessage secondResponse = await client.PostAsJsonAsync(
            new Uri("/tasks", UriKind.Relative),
            new { title = "Faked listener task", notes = "Suppressed" },
            ct);

        app.Events.AssertDispatched<TaskCreatedEvent>(e => e.Title == "Faked listener task");
        Assert.Equal(jobsBefore, app.Jobs.QueuedItems.Count);
    }

    [Fact]
    public async Task CliMakeEventAndMakeListener_GenerateValidStarterFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-events-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "DemoApp.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><RootNamespace>DemoApp</RootNamespace></PropertyGroup></Project>",
                ct);

            FakeTimeProvider clock = new();
            TestConsole eventConsole = new();
            int eventExit = await KernCliApp.RunAsync(
                ["make:event", "OrderPlaced", "--output", tempDir],
                eventConsole,
                clock,
                ct);
            Assert.Equal(0, eventExit);
            string eventFile = Path.Combine(tempDir, "Events", "OrderPlacedEvent.cs");
            Assert.True(File.Exists(eventFile));
            string eventContent = await File.ReadAllTextAsync(eventFile, ct);
            Assert.Contains("public sealed record OrderPlacedEvent(Guid EntityId) : IKernEvent;", eventContent, StringComparison.Ordinal);

            TestConsole listenerConsole = new();
            int listenerExit = await KernCliApp.RunAsync(
                ["make:listener", "OrderPlaced", "--output", tempDir],
                listenerConsole,
                clock,
                ct);
            Assert.Equal(0, listenerExit);
            string listenerFile = Path.Combine(tempDir, "Listeners", "OrderPlacedListener.cs");
            Assert.True(File.Exists(listenerFile));
            string listenerContent = await File.ReadAllTextAsync(listenerFile, ct);
            Assert.Contains("IKernEventListener<OrderPlacedEvent>", listenerContent, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TransactionInterceptor_RunsPostCommitListenersAndDiscardsOnRollback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernTransactionEventsInterceptor interceptor = new(NullLogger<KernTransactionEventsInterceptor>.Instance);

        List<string> trace = [];
        using FakeDbTransaction committedTx = new();
        interceptor.EnqueueAfterCommit(committedTx, "OrderPlaced", "ListenerA", _ =>
        {
            trace.Add("committed-1");
            return Task.CompletedTask;
        });
        interceptor.EnqueueAfterCommit(committedTx, "OrderPlaced", "FailingListener", _ =>
            throw new InvalidOperationException("post-commit boom"));
        interceptor.EnqueueAfterCommit(committedTx, "OrderPlaced", "ListenerB", _ =>
        {
            trace.Add("committed-2");
            return Task.CompletedTask;
        });

        await interceptor.TransactionCommittedAsync(committedTx, null!, ct);
        Assert.Equal(["committed-1", "committed-2"], trace);

        using FakeDbTransaction rolledBackTx = new();
        interceptor.EnqueueAfterCommit(rolledBackTx, "OrderPlaced", "ListenerC", _ =>
        {
            trace.Add("should-not-run");
            return Task.CompletedTask;
        });
        await interceptor.TransactionRolledBackAsync(rolledBackTx, null!, ct);
        await interceptor.TransactionCommittedAsync(rolledBackTx, null!, ct);
        Assert.Equal(["committed-1", "committed-2"], trace);

        // Abandoned transaction reused on pooled connector: TransactionStartedAsync clears stale callbacks.
        using FakeDbTransaction reusedTx = new();
        interceptor.EnqueueAfterCommit(reusedTx, "OrderPlaced", "StaleListener", _ =>
        {
            trace.Add("stale-leak");
            return Task.CompletedTask;
        });
        _ = await interceptor.TransactionStartedAsync(null!, null!, reusedTx, ct);
        await interceptor.TransactionCommittedAsync(reusedTx, null!, ct);
        Assert.Equal(["committed-1", "committed-2"], trace);

        // Synchronous Commit() with pending post-commit callbacks fails loudly and drains state.
        using FakeDbTransaction syncCommitTx = new();
        interceptor.EnqueueAfterCommit(syncCommitTx, "OrderPlaced", "SyncCommitListener", _ => Task.CompletedTask);
        Assert.Throws<InvalidOperationException>(() => interceptor.TransactionCommitted(syncCommitTx, null!));
        await interceptor.TransactionCommittedAsync(syncCommitTx, null!, ct);
    }

    [Fact]
    public async Task TransactionalDispatch_PostgresCommitStagesOutboxAndRunsPostCommit_RollbackDiscardsAll()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string adminUrl = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL")
            ?? "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

        await using Kern.Data.Testing.KernPostgresTestDatabase database = await Kern.Data.Testing.KernPostgresTestDatabase.CreateAsync(
            adminUrl,
            cancellationToken: ct);

        List<string> trace = [];
        List<string> handledJobs = [];

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureServices = services => services.AddSingleton(handledJobs),
            Register = static app =>
            {
                app.ListenQueued<OrderPlacedTestEvent, ReceiptTestJob, ReceiptTestJobHandler>(
                    map: static ev => new ReceiptTestJob(ev.OrderId),
                    jobName: "test.pg.receipt",
                    configureDispatch: static d => d.Queue = "emails");
            },
        };
        options.Packages.Add(new Kern.Data.KernPostgresPackage<Kern.Playground.Data.PlaygroundDbContext>(
            pg => pg.ConnectionString = database.ConnectionString));
        options.Packages.Add(new KernOutboxPackage(outbox =>
        {
            outbox.PostgresConnectionString = database.ConnectionString;
            outbox.EnableBackgroundRelay = false;
        }));
        options.Packages.Add(new KernJobsPackage(jobs =>
        {
            jobs.PostgresConnectionString = database.ConnectionString;
            jobs.EnableEmbeddedWorker = false;
        }));
        options.Packages.Add(new KernEventsPackage(events =>
        {
            events.ListenAtDispatch<OrderPlacedTestEvent>(
                (_, ev, _) =>
                {
                    trace.Add($"at-dispatch:{ev.OrderId}");
                    return Task.CompletedTask;
                },
                name: "AtDispatchRecorder");
            events.Listen<OrderPlacedTestEvent>(
                (_, ev, _) =>
                {
                    trace.Add($"post-commit:{ev.OrderId}");
                    return Task.CompletedTask;
                },
                name: "PostCommitRecorder");
        }));

        await using var app = KernApp.Build([], options);

        // Ensure outbox and queue schemas exist before opening user transactions.
        await app.Services.GetRequiredService<IOutboxStore>().EnsureSchemaAsync(ct);
        await app.Services.GetRequiredService<IQueueDriver>().EnsureSchemaAsync(ct);

        await using (AsyncServiceScope migrateScope = app.Services.CreateAsyncScope())
        {
            Kern.Playground.Data.PlaygroundDbContext db = migrateScope.ServiceProvider.GetRequiredService<Kern.Playground.Data.PlaygroundDbContext>();
            await db.Database.MigrateAsync(ct);
        }

        // 1. Rolled-back transaction: AtDispatch runs, but Sync post-commit and Outbox queued listener are discarded.
        await using (AsyncServiceScope rollbackScope = app.Services.CreateAsyncScope())
        {
            Kern.Playground.Data.PlaygroundDbContext db = rollbackScope.ServiceProvider.GetRequiredService<Kern.Playground.Data.PlaygroundDbContext>();
            IKernTransactionalEventDispatcher txEvents = rollbackScope.ServiceProvider.GetRequiredService<IKernTransactionalEventDispatcher>();

            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async token =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(token);
                await txEvents.DispatchInTransactionAsync(new OrderPlacedTestEvent(100, 1000), db, "order:100", token);
                Assert.Equal(["at-dispatch:100"], trace);
                await tx.RollbackAsync(token);
            }, ct);
        }

        Assert.Equal(["at-dispatch:100"], trace);
        OutboxStats afterRollback = await app.Services.GetRequiredService<IOutboxStore>().GetStatsAsync(ct);
        Assert.Equal(0, afterRollback.Pending);

        // 2. Committed transaction: AtDispatch runs before commit, Sync runs after commit, Outbox row relays to Postgres queue.
        trace.Clear();
        await using (AsyncServiceScope commitScope = app.Services.CreateAsyncScope())
        {
            Kern.Playground.Data.PlaygroundDbContext db = commitScope.ServiceProvider.GetRequiredService<Kern.Playground.Data.PlaygroundDbContext>();
            IKernTransactionalEventDispatcher txEvents = commitScope.ServiceProvider.GetRequiredService<IKernTransactionalEventDispatcher>();

            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async token =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(token);
                await txEvents.DispatchInTransactionAsync(new OrderPlacedTestEvent(200, 2000), db, "order:200", token);
                Assert.Equal(["at-dispatch:200"], trace);
                await tx.CommitAsync(token);
            }, ct);
        }

        Assert.Equal(["at-dispatch:200", "post-commit:200"], trace);
        OutboxStats afterCommit = await app.Services.GetRequiredService<IOutboxStore>().GetStatsAsync(ct);
        Assert.Equal(1, afterCommit.Pending);

        // Relay outbox -> Postgres queue -> process job.
        await using (AsyncServiceScope relayScope = app.Services.CreateAsyncScope())
        {
            KernOutboxRelayService relay = relayScope.ServiceProvider.GetRequiredService<KernOutboxRelayService>();
            OutboxRelayResult relayed = await relay.RelayBatchAsync(ct);
            Assert.Equal(1, relayed.Dispatched);
        }

        Kern.Jobs.Worker.KernQueueWorker worker = app.Services.GetRequiredService<Kern.Jobs.Worker.KernQueueWorker>();
        int processed = await worker.ProcessOnceAsync("emails", ct);
        Assert.Equal(1, processed);
        Assert.Equal(["receipt:200"], handledJobs);
    }

    private interface IAuditableTestEvent : IKernEvent
    {
        string AuditTag { get; }
    }

    private sealed record OrderPlacedTestEvent(int OrderId, long TotalCents) : IAuditableTestEvent
    {
        public string AuditTag => $"order:{OrderId}";
    }

    private sealed record UnlistenedTestEvent(int Id) : IKernEvent;

    private sealed class PackageOrderListener : IKernEventListener<OrderPlacedTestEvent>
    {
        private readonly List<string> _trace;

        public PackageOrderListener(List<string> trace) => _trace = trace;

        public Task HandleAsync(OrderPlacedTestEvent @event, CancellationToken cancellationToken)
        {
            _trace.Add($"package:{@event.OrderId}");
            return Task.CompletedTask;
        }
    }

    private sealed class AuditInterfaceListener : IKernEventListener<IAuditableTestEvent>
    {
        private readonly List<string> _trace;

        public AuditInterfaceListener(List<string> trace) => _trace = trace;

        public Task HandleAsync(IAuditableTestEvent @event, CancellationToken cancellationToken)
        {
            _trace.Add($"audit:{@event.AuditTag}");
            return Task.CompletedTask;
        }
    }

    private sealed class AppOrderListener : IKernEventListener<OrderPlacedTestEvent>
    {
        private readonly List<string> _trace;

        public AppOrderListener(List<string> trace) => _trace = trace;

        public Task HandleAsync(OrderPlacedTestEvent @event, CancellationToken cancellationToken)
        {
            _trace.Add($"app:{@event.OrderId}");
            return Task.CompletedTask;
        }
    }

    private sealed class TestEventContributorPackage : IKernPackage
    {
        public void Register(KernPackageRegistrar app) =>
            app.Events(static events => events.Listen<OrderPlacedTestEvent, PackageOrderListener>());
    }

    private sealed record ReceiptTestJob(int OrderId) : IKernJob;

    private sealed class ReceiptTestJobHandler : IKernJobHandler<ReceiptTestJob>
    {
        private readonly List<string> _handled;

        public ReceiptTestJobHandler(List<string> handled) => _handled = handled;

        public Task HandleAsync(ReceiptTestJob job, CancellationToken cancellationToken)
        {
            _handled.Add($"receipt:{job.OrderId}");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDbTransaction : System.Data.Common.DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;

        protected override System.Data.Common.DbConnection? DbConnection => null;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }
}
