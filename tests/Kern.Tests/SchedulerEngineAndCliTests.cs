using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Commands;
using Kern.Jobs.Scheduling;
using Kern.Jobs.Worker;
using Kern.Playground.Bootstrap;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class SchedulerEngineAndCliTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MultiNodeScheduler_ConcurrentTicksAgainstPostgres_EnqueueExactlyOncePerCronSlot()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        ExecutionRecorder recorder = new();

        const int nodeCount = 4;
        ServiceProvider[] nodes = new ServiceProvider[nodeCount];
        try
        {
            for (int i = 0; i < nodeCount; i++)
            {
                ServiceCollection services = new();
                services.AddLogging();
                services.AddSingleton<TimeProvider>(timeProvider);
                services.AddSingleton(recorder);
                services.AddKernJobs(jobs =>
                {
                    jobs.PostgresConnectionString = database.ConnectionString;
                    jobs.UseClientClock = true;
                    jobs.WorkerId = $"scheduler-node-{i}";
                    jobs.RegisterJob<ScheduledReportJob, ScheduledReportHandler>(name: "reports.generate");
                    jobs.Schedule<ScheduledReportJob>(
                        name: "reports.every-five-minutes",
                        cronExpression: "*/5 * * * *",
                        factory: static _ => new ScheduledReportJob("slot-run"),
                        timeZone: "UTC");
                });

                nodes[i] = services.BuildServiceProvider();
            }

            await nodes[0].GetRequiredService<IQueueDriver>().EnsureSchemaAsync(cancellationToken);
            await Task.WhenAll(nodes.Select(node =>
                node.GetRequiredService<IKernScheduler>().SyncAsync(cancellationToken)));

            // First cron slot at 12:05 UTC: all 4 nodes tick concurrently, only 1 enqueues.
            timeProvider.Advance(TimeSpan.FromMinutes(5));
            int[] firstCounts = await Task.WhenAll(nodes.Select(node =>
                Task.Run(
                    () => node.GetRequiredService<IKernScheduler>().TickOnceAsync(cancellationToken),
                    cancellationToken)));

            Assert.Equal(1, firstCounts.Sum());

            int processedFirst = await nodes[0].GetRequiredService<KernQueueWorker>()
                .ProcessOnceAsync("default", cancellationToken);
            Assert.Equal(1, processedFirst);
            Assert.Equal(1, recorder.Count);

            // Second cron slot at 12:10 UTC: again exactly 1 enqueue across all 4 nodes.
            timeProvider.Advance(TimeSpan.FromMinutes(5));
            int[] secondCounts = await Task.WhenAll(nodes.Select(node =>
                Task.Run(
                    () => node.GetRequiredService<IKernScheduler>().TickOnceAsync(cancellationToken),
                    cancellationToken)));

            Assert.Equal(1, secondCounts.Sum());

            int processedSecond = await nodes[1].GetRequiredService<KernQueueWorker>()
                .ProcessOnceAsync("default", cancellationToken);
            Assert.Equal(1, processedSecond);
            Assert.Equal(2, recorder.Count);
        }
        finally
        {
            foreach (ServiceProvider? node in nodes)
            {
                if (node is not null)
                {
                    await node.DisposeAsync();
                }
            }
        }
    }

    [Fact]
    public async Task Scheduler_SupportsIanaTimeZonesAndDstTransitions()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        // 2026-03-08 06:00 UTC is 01:00 EST in America/New_York, right before spring-forward DST at 02:00 -> 03:00 EDT.
        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 3, 8, 6, 0, 0, TimeSpan.Zero));
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<ExecutionRecorder>();
        services.AddKernJobs(static jobs =>
        {
            jobs.RegisterJob<ScheduledReportJob, ScheduledReportHandler>(name: "reports.generate");
            jobs.Schedule<ScheduledReportJob>(
                name: "reports.ny-morning",
                cronExpression: "0 9 * * *",
                factory: static _ => new ScheduledReportJob("ny-9am"),
                timeZone: "America/New_York");
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernScheduler scheduler = provider.GetRequiredService<IKernScheduler>();
        IReadOnlyList<ScheduleState> states = await scheduler.ListAsync(cancellationToken);

        ScheduleState nySchedule = Assert.Single(states);
        Assert.Equal("America/New_York", nySchedule.TimeZone);
        // 09:00 EDT (UTC-4) on 2026-03-08 is 13:00 UTC.
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 13, 0, 0, TimeSpan.Zero), nySchedule.NextRunAt);
    }

    [Fact]
    public void StartupValidation_CollectsAllScheduleBadInputsAtOnce()
    {
        KernJobsOptions options = new()
        {
            SchedulePollInterval = TimeSpan.Zero,
        };

        options.RegisterJob<ScheduledReportJob, ScheduledReportHandler>(name: "reports.generate");

        // Blank name, invalid cron, unknown timezone, unregistered job, null factory, invalid queue, duplicate name, impossible date.
        options.Schedule<ScheduledReportJob>(
            name: "",
            cronExpression: "not-a-cron",
            factory: null!,
            timeZone: "Mars/Olympus",
            configure: static s => s.Queue = "INVALID QUEUE");

        options.Schedule<UnregisteredScheduledJob>(
            name: "valid.schedule",
            cronExpression: "0 0 31 2 *",
            factory: static _ => new UnregisteredScheduledJob(),
            timeZone: "UTC");

        options.Schedule<ScheduledReportJob>(
            name: "valid.schedule",
            cronExpression: "*/5 * * * *",
            factory: static _ => new ScheduledReportJob("dup"),
            timeZone: " ");

        options.Schedules.Add(null!);

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernJobsValidator.Validate(options));

        Assert.Contains(exception.Errors, static p => p.Contains("SchedulePollInterval", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("Schedules[0].Name", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("Schedules[0].CronExpression", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("Schedules[0].Factory", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("Schedules[0].Options.TimeZone", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("Schedules[0].Options.Queue", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("UnregisteredScheduledJob", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("no future occurrences", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("duplicated", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("Schedules[2].Options.TimeZone", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static p => p.Contains("Schedules[3] must not be null", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CliCommands_ScheduleListAndScheduleRun_HandleGoodAndBadInputs()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ExecutionRecorder recorder = new();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(timeProvider);
                services.AddSingleton(recorder);
            },
        };

        options.Packages.Add(new KernJobsPackage(static jobs =>
        {
            jobs.RegisterJob<ScheduledReportJob, ScheduledReportHandler>(name: "reports.generate");
            jobs.Schedule<ScheduledReportJob>(
                name: "reports.hourly",
                cronExpression: "0 * * * *",
                factory: static _ => new ScheduledReportJob("hourly"),
                timeZone: "UTC");
        }));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        IReadOnlyList<IKernCommand> commands = KernApp.GetAllCommands(options);
        ScheduleListCommand listCommand = new();
        ScheduleRunCommand runCommand = new();

        // schedule:list rejects unknown args.
        TestConsole badListConsole = new();
        int badListExit = await listCommand.ExecuteAsync(
            new KernCommandContext(app, ["--unknown"], badListConsole, commands, timeProvider, options),
            cancellationToken);
        Assert.Equal(1, badListExit);
        Assert.Contains("Unknown option or argument", badListConsole.Output, StringComparison.Ordinal);

        // schedule:list renders registered schedule.
        TestConsole listConsole = new();
        listConsole.Profile.Width = 200;
        int listExit = await listCommand.ExecuteAsync(
            new KernCommandContext(app, [], listConsole, commands, timeProvider, options),
            cancellationToken);
        Assert.Equal(0, listExit);
        Assert.Contains("reports.hourly", listConsole.Output, StringComparison.Ordinal);
        Assert.Contains("0 * * * *", listConsole.Output, StringComparison.Ordinal);
        Assert.Contains("2026-12-30 13:00:00 UTC", listConsole.Output, StringComparison.Ordinal);

        // schedule:run bad inputs.
        foreach (string[] badArgs in new string[][]
        {
            [],
            ["reports.hourly", "extra"],
            ["--force"],
            ["Bad Name"],
            ["does.not.exist"],
        })
        {
            TestConsole badRunConsole = new();
            int badRunExit = await runCommand.ExecuteAsync(
                new KernCommandContext(app, badArgs, badRunConsole, commands, timeProvider, options),
                cancellationToken);
            Assert.Equal(1, badRunExit);
        }

        // schedule:run valid schedule enqueues and executes.
        TestConsole runConsole = new();
        int runExit = await runCommand.ExecuteAsync(
            new KernCommandContext(app, ["reports.hourly"], runConsole, commands, timeProvider, options),
            cancellationToken);
        Assert.Equal(0, runExit);
        Assert.Contains("Triggered schedule 'reports.hourly'", runConsole.Output, StringComparison.Ordinal);

        int processed = await app.Services.GetRequiredService<KernQueueWorker>()
            .ProcessOnceAsync("default", cancellationToken);
        Assert.Equal(1, processed);
        Assert.Equal(1, recorder.Count);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Scheduler_EmitsRedactedDiagnosticsTracesAndMetrics()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const string secretPayload = "super-secret-payload-token-98765";

        ConcurrentQueue<Activity> activities = new();
        ConcurrentQueue<(string Name, long Value, Dictionary<string, object?> Tags)> measurements = new();

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => source.Name == KernDiagnostics.JobsName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == KernDiagnostics.JobsName &&
                instrument.Name == "kern.schedules.triggered")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            Dictionary<string, object?> tagMap = [];
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                tagMap[tag.Key] = tag.Value;
            }

            measurements.Enqueue((instrument.Name, value, tagMap));
        });
        meterListener.Start();

        FakeTimeProvider timeProvider = new(_fixedNow);
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<ExecutionRecorder>();
        services.AddKernJobs(static jobs =>
        {
            jobs.RegisterJob<ScheduledReportJob, ScheduledReportHandler>(name: "reports.secret");
            jobs.Schedule<ScheduledReportJob>(
                name: "reports.redacted",
                cronExpression: "*/5 * * * *",
                factory: static _ => new ScheduledReportJob(secretPayload),
                timeZone: "UTC");
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernScheduler scheduler = provider.GetRequiredService<IKernScheduler>();
        ScheduleTriggerResult result = await scheduler.TriggerAsync("reports.redacted", cancellationToken);
        Assert.True(result.Enqueued);

        Activity dispatchActivity = Assert.Single(
            activities,
            static a => a.OperationName == "kern.schedule.dispatch" &&
                        Equals(a.GetTagItem("kern.schedule.name"), "reports.redacted"));

        Assert.Equal("manual", dispatchActivity.GetTagItem("kern.schedule.trigger"));
        Assert.Equal("enqueued", dispatchActivity.GetTagItem("kern.schedule.outcome"));
        Assert.Equal("reports.secret", dispatchActivity.GetTagItem("kern.job.type"));

        foreach (KeyValuePair<string, object?> tag in dispatchActivity.TagObjects)
        {
            Assert.DoesNotContain(secretPayload, tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }

        Assert.Contains(
            measurements,
            static m => m.Name == "kern.schedules.triggered" &&
                        m.Value == 1 &&
                        Equals(m.Tags["kern.schedule.name"], "reports.redacted") &&
                        Equals(m.Tags["kern.schedule.outcome"], "enqueued"));
    }

    [Fact]
    public async Task Playground_WiresRecurringScheduleAndExecutesViaCli()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create();
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static builder => builder.WebHost.UseTestServer();

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        IReadOnlyList<IKernCommand> commands = KernApp.GetAllCommands(options);
        Assert.Contains(commands, static c => c.Name == "schedule:list");
        Assert.Contains(commands, static c => c.Name == "schedule:run");

        TestConsole listConsole = new();
        listConsole.Profile.Width = 200;
        int listExit = await new ScheduleListCommand().ExecuteAsync(
            new KernCommandContext(app, [], listConsole, commands, TimeProvider.System, options),
            cancellationToken);
        Assert.Equal(0, listExit);
        Assert.Contains("playground.hourly-task-summary", listConsole.Output, StringComparison.Ordinal);

        TestConsole runConsole = new();
        int runExit = await new ScheduleRunCommand().ExecuteAsync(
            new KernCommandContext(app, ["playground.hourly-task-summary"], runConsole, commands, TimeProvider.System, options),
            cancellationToken);
        Assert.Equal(0, runExit);

        int processed = await app.Services.GetRequiredService<KernQueueWorker>()
            .ProcessOnceAsync("default", cancellationToken);
        Assert.Equal(1, processed);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Scheduler_RecordRunFailure_DoesNotAbortSiblingClaimedSlots()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ExecutionRecorder recorder = new();
        InMemoryScheduleStore innerStore = new(timeProvider);

        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton(recorder);
        services.AddKernJobs(static jobs =>
        {
            jobs.RegisterJob<ScheduledReportJob, ScheduledReportHandler>(name: "reports.generate");
            jobs.Schedule<ScheduledReportJob>(
                name: "reports.first",
                cronExpression: "*/5 * * * *",
                factory: static _ => new ScheduledReportJob("first"),
                timeZone: "UTC");
            jobs.Schedule<ScheduledReportJob>(
                name: "reports.second",
                cronExpression: "*/5 * * * *",
                factory: static _ => new ScheduledReportJob("second"),
                timeZone: "UTC");
        });
        services.AddSingleton<IScheduleStore>(new FailingRecordRunStore(innerStore));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernScheduler scheduler = provider.GetRequiredService<IKernScheduler>();
        await scheduler.SyncAsync(cancellationToken);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        int enqueued = await scheduler.TickOnceAsync(cancellationToken);
        Assert.Equal(2, enqueued);

        int processed = await provider.GetRequiredService<KernQueueWorker>()
            .ProcessOnceAsync("default", cancellationToken);
        Assert.Equal(2, processed);
        Assert.Equal(2, recorder.Count);
    }

    private static string GetAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;

    private sealed class FailingRecordRunStore(IScheduleStore inner) : IScheduleStore
    {
        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) =>
            inner.EnsureSchemaAsync(cancellationToken);

        public Task SyncSchedulesAsync(
            IReadOnlyList<ScheduleDefinition> schedules,
            Func<string, DateTimeOffset, DateTimeOffset?> computeNextRun,
            CancellationToken cancellationToken = default) =>
            inner.SyncSchedulesAsync(schedules, computeNextRun, cancellationToken);

        public Task<IReadOnlyList<ClaimedScheduleSlot>> ClaimDueAsync(
            IReadOnlyList<string> scheduleNames,
            int maxBatchSize,
            Func<string, DateTimeOffset, DateTimeOffset?> computeNextRun,
            CancellationToken cancellationToken = default) =>
            inner.ClaimDueAsync(scheduleNames, maxBatchSize, computeNextRun, cancellationToken);

        public Task RecordRunAsync(string name, DateTimeOffset runAt, long? jobId, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("Simulated transient metadata store failure."));

        public Task<ScheduleState?> GetAsync(string name, CancellationToken cancellationToken = default) =>
            inner.GetAsync(name, cancellationToken);

        public Task<IReadOnlyList<ScheduleState>> ListAsync(CancellationToken cancellationToken = default) =>
            inner.ListAsync(cancellationToken);
    }

    private sealed record ScheduledReportJob(string Tag) : IKernJob;

    private sealed record UnregisteredScheduledJob : IKernJob;

    private sealed class ExecutionRecorder
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Record() => Interlocked.Increment(ref _count);
    }

    private sealed class ScheduledReportHandler(ExecutionRecorder recorder) : IKernJobHandler<ScheduledReportJob>
    {
        public Task HandleAsync(ScheduledReportJob job, CancellationToken cancellationToken)
        {
            recorder.Record();
            return Task.CompletedTask;
        }
    }
}
