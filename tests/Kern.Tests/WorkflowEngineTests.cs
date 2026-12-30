using System.Collections.Concurrent;
using System.Text.Json;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Worker;
using Kern.Jobs.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class WorkflowEngineTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";
    private const string _defaultQueue = "default";
    private const string _payloadSecretSentinel = "SensitiveWorkflowSecret987!";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan[] _zeroBackoff = [TimeSpan.Zero];
    private static readonly string[] _replayStepKeys = ["step.one", "step.two", "step.three"];
    private static readonly string[] _sleepStepKeys = ["before", "sleep.relative", "middle", "sleep.absolute", "after"];

    [Fact]
    public async Task ReplayCaching_DoesNotReexecuteCompletedStepsOnRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        StepLog log = new();
        await using ServiceProvider provider = CreateInMemoryProvider(
            new FakeTimeProvider(_fixedNow),
            static jobs => jobs.RegisterWorkflow<ReplayWorkflow, ReplayWorkflowHandler>("test.replay", static wf =>
            {
                wf.MaxAttempts = 3;
                wf.Backoff = _zeroBackoff;
            }),
            services => services.AddSingleton(log));

        IKernWorkflowEngine engine = provider.GetRequiredService<IKernWorkflowEngine>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();
        WorkflowStartResult started = await engine.StartAsync(new ReplayWorkflow("order-42"), cancellationToken: ct);
        Assert.True(started.Created);

        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(WorkflowStatus.Pending, (await engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);
        Assert.Equal((1, 1), (log.GetCount("step.one"), log.GetCount("step.two")));
        Assert.Null(log.FinalOutput);

        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        WorkflowRunDetails completed = (await engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal(WorkflowStatus.Completed, completed.Run.Status);
        Assert.Equal((1, 2), (log.GetCount("step.one"), log.GetCount("step.two")));
        Assert.Equal("computed:order-42:done", log.FinalOutput);
        Assert.Equal(_replayStepKeys, completed.Steps.Select(static s => s.StepKey));
    }

    [Fact]
    public async Task SleepAsync_And_SleepUntilAsync_SuspendAndResumeDeterministically()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        StepLog log = new();
        await using ServiceProvider provider = CreateInMemoryProvider(
            clock,
            static jobs => jobs.RegisterWorkflow<SleepWorkflow, SleepWorkflowHandler>("test.sleep", static wf => wf.Backoff = _zeroBackoff),
            services => services.AddSingleton(log));

        IKernWorkflowEngine engine = provider.GetRequiredService<IKernWorkflowEngine>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();
        DateTimeOffset wakeTarget = _fixedNow + TimeSpan.FromMinutes(15);
        WorkflowStartResult started = await engine.StartAsync(new SleepWorkflow(TimeSpan.FromMinutes(5), wakeTarget), cancellationToken: ct);

        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        WorkflowRunDetails sleepingRelative = (await engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal(WorkflowStatus.Sleeping, sleepingRelative.Run.Status);
        Assert.Equal(_fixedNow + TimeSpan.FromMinutes(5), sleepingRelative.Run.WakeAt);
        Assert.Equal((1, 0, 0), (log.GetCount("before"), log.GetCount("middle"), log.GetCount("after")));

        clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        Assert.Equal(0, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(WorkflowStatus.Sleeping, (await engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        WorkflowRunDetails sleepingAbsolute = (await engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal(WorkflowStatus.Sleeping, sleepingAbsolute.Run.Status);
        Assert.Equal(wakeTarget, sleepingAbsolute.Run.WakeAt);
        Assert.Equal((1, 1, 0), (log.GetCount("before"), log.GetCount("middle"), log.GetCount("after")));

        clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        Assert.Equal(0, await worker.ProcessOnceAsync(cancellationToken: ct));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        WorkflowRunDetails completed = (await engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal(WorkflowStatus.Completed, completed.Run.Status);
        Assert.Equal((1, 1, 1), (log.GetCount("before"), log.GetCount("middle"), log.GetCount("after")));
        Assert.Equal(_sleepStepKeys, completed.Steps.Select(static s => s.StepKey));

        // Zero-duration SleepAsync and past/now SleepUntilAsync complete without suspending.
        StepLog zeroLog = new();
        await using ServiceProvider zeroProvider = CreateInMemoryProvider(
            new FakeTimeProvider(_fixedNow),
            static jobs => jobs.RegisterWorkflow<SleepWorkflow, SleepWorkflowHandler>("test.sleep"),
            services => services.AddSingleton(zeroLog));

        IKernWorkflowEngine zeroEngine = zeroProvider.GetRequiredService<IKernWorkflowEngine>();
        WorkflowStartResult zeroStarted = await zeroEngine.StartAsync(new SleepWorkflow(TimeSpan.Zero, _fixedNow), cancellationToken: ct);
        Assert.Equal(1, await zeroProvider.GetRequiredService<KernQueueWorker>().ProcessOnceAsync(cancellationToken: ct));
        WorkflowRunDetails zeroDetails = (await zeroEngine.GetDetailsAsync(zeroStarted.RunId, ct))!;
        Assert.Equal(WorkflowStatus.Completed, zeroDetails.Run.Status);
        Assert.Equal((1, 1, 1), (zeroLog.GetCount("before"), zeroLog.GetCount("middle"), zeroLog.GetCount("after")));
        Assert.Equal(_sleepStepKeys, zeroDetails.Steps.Select(static s => s.StepKey));
    }

    [Fact]
    public async Task WaitForAsync_HappyPath_And_OnTokenCreated()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        StepLog log = new();
        await using ServiceProvider provider = CreateInMemoryProvider(
            new FakeTimeProvider(_fixedNow),
            static jobs => jobs.RegisterWorkflow<WaitWorkflow, WaitWorkflowHandler>("test.wait"),
            services => services.AddSingleton(log));

        IKernWorkflowEngine engine = provider.GetRequiredService<IKernWorkflowEngine>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();
        WorkflowStartResult started = await engine.StartAsync(new WaitWorkflow("request-7"), cancellationToken: ct);

        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.True(log.TokenExistedInStoreWhenCreated);
        Assert.NotNull(log.CreatedTokenId);
        Assert.Equal((1, 0), (log.GetCount("prepare"), log.GetCount("apply")));
        Assert.Equal(WorkflowStatus.Waiting, (await engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);

        Assert.Equal(0, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(WorkflowStatus.Waiting, (await engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);

        DecisionPayload decision = new(Approved: true, Note: "Ship it");
        WorkflowTokenResolveResult resolved = await engine.ResolveTokenAsync(log.CreatedTokenId, decision, ct);
        Assert.True(resolved.Resolved);
        Assert.Equal(started.RunId, resolved.RunId);

        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        WorkflowRunDetails completed = (await engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal(WorkflowStatus.Completed, completed.Run.Status);
        Assert.Equal((1, 1), (log.GetCount("prepare"), log.GetCount("apply")));
        Assert.Equal("prepared:request-7", log.FinalOutput);
        Assert.Equal(decision, log.AppliedDecision);
        Assert.Equal("resolved", Assert.Single(completed.Tokens).Status);
    }

    [Fact]
    public async Task WaitForAsync_Timeout_CaughtAndCompensated_And_UncaughtFails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (WorkflowRunDetails caught, int caughtCompensated) = await RunTimeoutScenarioAsync(catchTimeout: true, ct);
        Assert.Equal(WorkflowStatus.Completed, caught.Run.Status);
        Assert.Equal(1, caughtCompensated);
        Assert.Equal("expired", Assert.Single(caught.Tokens).Status);

        (WorkflowRunDetails uncaught, int uncaughtCompensated) = await RunTimeoutScenarioAsync(catchTimeout: false, ct);
        Assert.Equal(WorkflowStatus.Failed, uncaught.Run.Status);
        Assert.Equal(nameof(WorkflowTokenTimeoutException), uncaught.Run.FailureType);
        Assert.Equal(0, uncaughtCompensated);
    }

    [Fact]
    public async Task ReplayMismatch_ThrowsWorkflowReplayException_AndFailsWithoutRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        StepLog log = new();
        await using ServiceProvider provider = CreateInMemoryProvider(
            new FakeTimeProvider(_fixedNow),
            static jobs => jobs.RegisterWorkflow<MismatchWorkflow, MismatchWorkflowHandler>("test.mismatch", static wf =>
            {
                wf.MaxAttempts = 5;
                wf.Backoff = _zeroBackoff;
            }),
            services => services.AddSingleton(log));

        IKernWorkflowEngine engine = provider.GetRequiredService<IKernWorkflowEngine>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();
        WorkflowStartResult started = await engine.StartAsync(new MismatchWorkflow(), cancellationToken: ct);

        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));

        WorkflowRunDetails details = (await engine.GetDetailsAsync(started.RunId, ct))!;
        Assert.Equal(WorkflowStatus.Failed, details.Run.Status);
        Assert.Equal(nameof(WorkflowReplayException), details.Run.FailureType);
        Assert.Equal(2, log.GetCount("mismatch.exec"));
        Assert.Equal(0, await worker.ProcessOnceAsync(cancellationToken: ct));
    }

    [Theory]
    [InlineData("{not-valid-json-" + _payloadSecretSentinel)]
    [InlineData("{\"value\":\"ok\",\"unexpectedSecret\":\"" + _payloadSecretSentinel + "\"}")]
    public async Task InvalidPayload_And_Failure_NeverLeakSecrets(string badJson)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ServiceProvider provider = CreateInMemoryProvider(
            new FakeTimeProvider(_fixedNow),
            static jobs => jobs.RegisterWorkflow<SecretWorkflow, SecretWorkflowHandler>("test.secret"));

        IWorkflowStore store = provider.GetRequiredService<IWorkflowStore>();
        IQueueDriver driver = provider.GetRequiredService<IQueueDriver>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        Guid badInputRunId = Guid.CreateVersion7();
        _ = await store.CreateRunAsync(new WorkflowCreateRequest(badInputRunId, "test.secret", _defaultQueue, badJson, 3, null), ct);
        await EnqueueAdvanceAsync(driver, badInputRunId, ct);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        AssertSanitizedJsonFailure((await store.GetDetailsAsync(badInputRunId, ct))!.Run);

        Guid badStepRunId = Guid.CreateVersion7();
        _ = await store.CreateRunAsync(new WorkflowCreateRequest(badStepRunId, "test.secret", _defaultQueue, "{\"value\":\"ok\"}", 3, null), ct);
        LeasedWorkflowRun leased = (await store.TryAcquireRunLeaseAsync(badStepRunId, "seed", TimeSpan.FromSeconds(30), ct))!;
        Assert.True(await store.AppendStepAsync(badStepRunId, leased.LeaseToken, 0, "secret.step", "step", badJson, ct));
        _ = await store.RecordFailureOrRetryAsync(badStepRunId, leased.LeaseToken, "Seed", "Re-run", 3, ct);
        await EnqueueAdvanceAsync(driver, badStepRunId, ct);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        AssertSanitizedJsonFailure((await store.GetDetailsAsync(badStepRunId, ct))!.Run);
    }

    [Fact]
    public async Task MultiNodePostgres_TwoWorkersDrainConcurrentWorkflowsAndTokens()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int workflowCount = 12;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct);

        ClusterTracker tracker = new();
        await using ServiceProvider node1 = CreatePostgresProvider(database.ConnectionString, "node-1", tracker);
        await using ServiceProvider node2 = CreatePostgresProvider(database.ConnectionString, "node-2", tracker);

        IQueueDriver driver = node1.GetRequiredService<IQueueDriver>();
        await driver.EnsureSchemaAsync(ct);
        await node1.GetRequiredService<IWorkflowStore>().EnsureSchemaAsync(ct);

        IKernWorkflowEngine engine1 = node1.GetRequiredService<IKernWorkflowEngine>();
        IKernWorkflowEngine engine2 = node2.GetRequiredService<IKernWorkflowEngine>();
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
        using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
        Task[] workerTasks =
        [
            node1.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token),
            node2.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token),
        ];

        try
        {
            Guid[] runIds = new Guid[workflowCount];
            for (int i = 0; i < workflowCount; i++)
            {
                WorkflowStartResult started = await (i % 2 == 0 ? engine1 : engine2).StartAsync(new ClusterWorkflow(i), cancellationToken: timeoutCts.Token);
                Assert.True(started.Created);
                runIds[i] = started.RunId;
            }

            await WaitForAllStatusAsync(engine1, runIds, WorkflowStatus.Waiting, workerTasks, timeoutCts.Token);

            for (int i = 0; i < workflowCount; i++)
            {
                string tokenId = Assert.Single((await engine1.GetDetailsAsync(runIds[i], timeoutCts.Token))!.Tokens).TokenId;
                Assert.Equal(tokenId, tracker.Tokens[i]);
                Assert.True((await (i % 2 == 0 ? engine2 : engine1).ResolveTokenAsync(tokenId, new DecisionPayload(true, $"ok-{i}"), timeoutCts.Token)).Resolved);
            }

            await WaitForAllStatusAsync(engine2, runIds, WorkflowStatus.Completed, workerTasks, timeoutCts.Token);
        }
        finally
        {
            await workerCts.CancelAsync();
            await Task.WhenAll(workerTasks);
        }

        Assert.Equal((workflowCount, workflowCount), (tracker.PrepareCounts.Count, tracker.FinalizeCounts.Count));
        Assert.All(tracker.PrepareCounts.Values, static count => Assert.Equal(1, count));
        Assert.All(tracker.FinalizeCounts.Values, static count => Assert.Equal(1, count));
        for (int i = 0; i < workflowCount; i++)
        {
            Assert.Equal((i * 10, $"ok-{i}"), tracker.FinalResults[i]);
        }

        QueueSizes sizes = await driver.GetSizesAsync(_defaultQueue, ct);
        // Each WaitForAsync(Timeout = 5m) schedules one deduped delayed timeout job that no-ops once the run is terminal.
        Assert.Equal((0, workflowCount, 0, 0), (sizes.Pending, sizes.Delayed, sizes.Reserved, sizes.Failed));
    }

    private static async Task<(WorkflowRunDetails Details, int CompensatedCount)> RunTimeoutScenarioAsync(bool catchTimeout, CancellationToken ct)
    {
        FakeTimeProvider clock = new(_fixedNow);
        StepLog log = new();
        await using ServiceProvider provider = CreateInMemoryProvider(
            clock,
            static jobs => jobs.RegisterWorkflow<TimeoutWorkflow, TimeoutWorkflowHandler>("test.timeout", static wf =>
            {
                wf.MaxAttempts = 2;
                wf.Backoff = _zeroBackoff;
            }),
            services => services.AddSingleton(log));

        IKernWorkflowEngine engine = provider.GetRequiredService<IKernWorkflowEngine>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();
        WorkflowStartResult started = await engine.StartAsync(new TimeoutWorkflow(catchTimeout, TimeSpan.FromMinutes(10)), cancellationToken: ct);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(WorkflowStatus.Waiting, (await engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);

        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        if (!catchTimeout)
        {
            Assert.Equal(WorkflowStatus.Pending, (await engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);
            Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        }

        return ((await engine.GetDetailsAsync(started.RunId, ct))!, log.GetCount("compensate.timeout"));
    }

    private static void AssertSanitizedJsonFailure(WorkflowRunSummary run)
    {
        Assert.Equal(WorkflowStatus.Failed, run.Status);
        Assert.Equal(nameof(JsonException), run.FailureType);
        Assert.Equal("Workflow input or step payload could not be deserialized.", run.FailureMessage);
        Assert.DoesNotContain(_payloadSecretSentinel, run.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("unexpectedSecret", run.FailureMessage, StringComparison.Ordinal);
    }

    private static Task<QueueEnqueueResult> EnqueueAdvanceAsync(IQueueDriver driver, Guid runId, CancellationToken ct) =>
        driver.PushAsync(new QueueEnqueueItem(
            _defaultQueue,
            "kern.workflow.advance",
            $$"""{"runId":"{{runId:D}}"}""",
            3,
            TimeSpan.Zero,
            null), ct);

    private static async Task WaitForAllStatusAsync(
        IKernWorkflowEngine engine,
        Guid[] runIds,
        WorkflowStatus expectedStatus,
        Task[] workerTasks,
        CancellationToken ct)
    {
        while (true)
        {
            foreach (Task workerTask in workerTasks)
            {
                if (workerTask.IsFaulted)
                {
                    await workerTask;
                }
            }

            int matching = 0;
            foreach (Guid runId in runIds)
            {
                WorkflowRunDetails? details = await engine.GetDetailsAsync(runId, ct);
                if (details?.Run.Status is WorkflowStatus.Failed or WorkflowStatus.Cancelled)
                {
                    Assert.Fail($"Workflow {runId} ended as {details.Run.Status}: {details.Run.FailureType} - {details.Run.FailureMessage}");
                }

                if (details?.Run.Status == expectedStatus)
                {
                    matching++;
                }
            }

            if (matching == runIds.Length)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
        }
    }

    private static ServiceProvider CreateInMemoryProvider(
        TimeProvider timeProvider,
        Action<KernJobsOptions> configureJobs,
        Action<IServiceCollection>? configureServices = null)
    {
        ServiceCollection services = new();
        services.AddSingleton(timeProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        configureServices?.Invoke(services);
        services.AddKernJobs(configureJobs);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider CreatePostgresProvider(string connectionString, string workerId, ClusterTracker tracker)
    {
        ServiceCollection services = new();
        services.AddSingleton(tracker);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddKernJobs(options =>
        {
            options.DefaultQueue = _defaultQueue;
            options.WorkerId = workerId;
            options.PostgresConnectionString = connectionString;
            options.MaxConcurrency = 4;
            options.BatchSize = 8;
            options.Lease = TimeSpan.FromSeconds(30);
            options.Heartbeat = TimeSpan.FromSeconds(10);
            options.ReapInterval = TimeSpan.FromSeconds(15);
            options.IdlePollMin = TimeSpan.FromMilliseconds(15);
            options.IdlePollMax = TimeSpan.FromMilliseconds(80);
            options.RegisterWorkflow<ClusterWorkflow, ClusterWorkflowHandler>("test.cluster");
        });
        return services.BuildServiceProvider();
    }

    private static string GetAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") is { Length: > 0 } configured && !string.IsNullOrWhiteSpace(configured)
            ? configured
            : _defaultPostgresConnectionString;

    private sealed record DecisionPayload(bool Approved, string Note);
    private sealed record ReplayWorkflow(string Input) : IKernWorkflow;
    private sealed record SleepWorkflow(TimeSpan RelativeDelay, DateTimeOffset WakeAt) : IKernWorkflow;
    private sealed record WaitWorkflow(string RequestId) : IKernWorkflow;
    private sealed record TimeoutWorkflow(bool CatchTimeout, TimeSpan Timeout) : IKernWorkflow;
    private sealed record MismatchWorkflow : IKernWorkflow;
    private sealed record SecretWorkflow(string Value) : IKernWorkflow;
    private sealed record ClusterWorkflow(int Index) : IKernWorkflow;

    private sealed class StepLog
    {
        private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
        public string? FinalOutput { get; set; }
        public string? CreatedTokenId { get; set; }
        public bool TokenExistedInStoreWhenCreated { get; set; }
        public DecisionPayload? AppliedDecision { get; set; }
        public int Increment(string key) => _counts.AddOrUpdate(key, 1, static (_, c) => c + 1);
        public Task IncAsync(string key)
        {
            Increment(key);
            return Task.CompletedTask;
        }
        public int GetCount(string key) => _counts.GetValueOrDefault(key);
    }

    private sealed class ClusterTracker
    {
        public ConcurrentDictionary<int, int> PrepareCounts { get; } = new();
        public ConcurrentDictionary<int, int> FinalizeCounts { get; } = new();
        public ConcurrentDictionary<int, string> Tokens { get; } = new();
        public ConcurrentDictionary<int, (int Prepared, string Note)> FinalResults { get; } = new();
    }

    private sealed class ReplayWorkflowHandler(StepLog log) : IKernWorkflowHandler<ReplayWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, ReplayWorkflow workflow, CancellationToken ct)
        {
            string stepOne = await run.StepAsync("step.one", _ =>
            {
                log.Increment("step.one");
                return Task.FromResult($"computed:{workflow.Input}");
            }, ct);
            string stepTwo = await run.StepAsync("step.two", _ =>
                log.Increment("step.two") == 1
                    ? throw new InvalidOperationException("transient boom")
                    : Task.FromResult($"{stepOne}:done"), ct);
            await run.DoAsync("step.three", _ =>
            {
                log.FinalOutput = stepTwo;
                return Task.CompletedTask;
            }, ct);
        }
    }

    private sealed class SleepWorkflowHandler(StepLog log) : IKernWorkflowHandler<SleepWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, SleepWorkflow workflow, CancellationToken ct)
        {
            await run.DoAsync("before", _ => log.IncAsync("before"), ct);
            await run.SleepAsync("sleep.relative", workflow.RelativeDelay, ct);
            await run.DoAsync("middle", _ => log.IncAsync("middle"), ct);
            await run.SleepUntilAsync("sleep.absolute", workflow.WakeAt, ct);
            await run.DoAsync("after", _ => log.IncAsync("after"), ct);
        }
    }

    private sealed class WaitWorkflowHandler(StepLog log, IWorkflowStore store) : IKernWorkflowHandler<WaitWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, WaitWorkflow workflow, CancellationToken ct)
        {
            string prepared = await run.StepAsync("prepare", _ =>
            {
                log.Increment("prepare");
                return Task.FromResult($"prepared:{workflow.RequestId}");
            }, ct);
            DecisionPayload decision = await run.WaitForAsync<DecisionPayload>(
                "await.decision",
                new WorkflowWaitOptions
                {
                    Timeout = TimeSpan.FromHours(1),
                    OnTokenCreated = async (tokenId, tokenCt) =>
                    {
                        WorkflowRunDetails? details = await store.GetDetailsAsync(run.RunId, tokenCt);
                        log.CreatedTokenId = tokenId;
                        log.TokenExistedInStoreWhenCreated =
                            details?.Run.Status == WorkflowStatus.Waiting &&
                            details.Tokens.Any(t => string.Equals(t.TokenId, tokenId, StringComparison.Ordinal) &&
                                                    string.Equals(t.Status, "pending", StringComparison.Ordinal));
                    },
                },
                ct);
            await run.DoAsync("apply", _ =>
            {
                log.Increment("apply");
                log.FinalOutput = prepared;
                log.AppliedDecision = decision;
                return Task.CompletedTask;
            }, ct);
        }
    }

    private sealed class TimeoutWorkflowHandler(StepLog log) : IKernWorkflowHandler<TimeoutWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, TimeoutWorkflow workflow, CancellationToken ct)
        {
            WorkflowWaitOptions options = new() { Timeout = workflow.Timeout };
            if (!workflow.CatchTimeout)
            {
                _ = await run.WaitForAsync<DecisionPayload>("await.decision", options, ct);
                return;
            }

            try
            {
                _ = await run.WaitForAsync<DecisionPayload>("await.decision", options, ct);
            }
            catch (WorkflowTokenTimeoutException)
            {
                await run.DoAsync("compensate.timeout", _ => log.IncAsync("compensate.timeout"), ct);
            }
        }
    }

    private sealed class MismatchWorkflowHandler(StepLog log) : IKernWorkflowHandler<MismatchWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, MismatchWorkflow workflow, CancellationToken ct)
        {
            if (log.Increment("mismatch.exec") == 1)
            {
                _ = await run.StepAsync("step.original", static _ => Task.FromResult(1), ct);
                throw new InvalidOperationException("force replay");
            }

            _ = await run.StepAsync("step.changed", static _ => Task.FromResult(2), ct);
        }
    }

    private sealed class SecretWorkflowHandler : IKernWorkflowHandler<SecretWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, SecretWorkflow workflow, CancellationToken ct) =>
            _ = await run.StepAsync("secret.step", _ => Task.FromResult(workflow.Value), ct);
    }

    private sealed class ClusterWorkflowHandler(ClusterTracker tracker) : IKernWorkflowHandler<ClusterWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, ClusterWorkflow workflow, CancellationToken ct)
        {
            int prepared = await run.StepAsync("prepare", _ =>
            {
                tracker.PrepareCounts.AddOrUpdate(workflow.Index, 1, static (_, c) => c + 1);
                return Task.FromResult(workflow.Index * 10);
            }, ct);
            DecisionPayload decision = await run.WaitForAsync<DecisionPayload>(
                "await.decision",
                new WorkflowWaitOptions
                {
                    Timeout = TimeSpan.FromMinutes(5),
                    OnTokenCreated = (tokenId, _) =>
                    {
                        tracker.Tokens[workflow.Index] = tokenId;
                        return Task.CompletedTask;
                    },
                },
                ct);
            await run.DoAsync("finalize", _ =>
            {
                tracker.FinalizeCounts.AddOrUpdate(workflow.Index, 1, static (_, c) => c + 1);
                tracker.FinalResults[workflow.Index] = (prepared, decision.Note);
                return Task.CompletedTask;
            }, ct);
        }
    }
}
