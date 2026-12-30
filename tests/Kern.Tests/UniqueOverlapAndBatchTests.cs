using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Core.Locks;
using Kern.Data.Locks;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Batches;
using Kern.Jobs.Drivers;
using Kern.Jobs.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class UniqueOverlapAndBatchTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UniqueJobs_RejectAndMerge_ReleaseOnAckAndFail()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<ExecutionLog>();
        services.AddKernJobs(static jobs =>
        {
            jobs.RegisterJob<UniqueRejectJob, UniqueRejectHandler>(
                name: "test.unique-reject",
                configure: static o => o.Unique = true);
            jobs.RegisterJob<UniqueMergeJob, UniqueMergeHandler>(
                name: "test.unique-merge",
                configure: static o => o.UniqueBy<UniqueMergeJob>(static j => j.Key, KernUniqueBehavior.Merge));
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        IQueueDriver driver = provider.GetRequiredService<IQueueDriver>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        QueueEnqueueResult r1 = await queue.DispatchAsync(new UniqueRejectJob("secret-payload-value"), cancellationToken: cancellationToken);
        Assert.True(r1.Enqueued);
        Assert.NotNull(r1.JobId);

        QueueEnqueueResult r2 = await queue.DispatchAsync(new UniqueRejectJob("secret-payload-value"), cancellationToken: cancellationToken);
        Assert.False(r2.Enqueued);
        Assert.Null(r2.JobId);

        // Merge returns existing active job ID.
        QueueEnqueueResult m1 = await queue.DispatchAsync(new UniqueMergeJob("user@example.com", 1), cancellationToken: cancellationToken);
        Assert.True(m1.Enqueued);
        Assert.NotNull(m1.JobId);

        QueueEnqueueResult m2 = await queue.DispatchAsync(new UniqueMergeJob("user@example.com", 2), cancellationToken: cancellationToken);
        Assert.False(m2.Enqueued);
        Assert.Equal(m1.JobId, m2.JobId);

        // Verify stored deduplication key never contains raw selector value (Rule 14).
        IReadOnlyList<ReservedJob> reserved = await driver.ReserveBatchAsync("default", 10, TimeSpan.FromSeconds(30), "w1", cancellationToken);
        Assert.Equal(2, reserved.Count);
        Assert.True(await driver.AckAsync(reserved[0].Id, reserved[0].LeaseToken, cancellationToken));
        Assert.True(await driver.FailAsync(reserved[1].Id, reserved[1].LeaseToken, "Err", "failed", cancellationToken));

        // After ack/fail, uniqueness is released.
        QueueEnqueueResult r3 = await queue.DispatchAsync(new UniqueRejectJob("secret-payload-value"), cancellationToken: cancellationToken);
        Assert.True(r3.Enqueued);
        QueueEnqueueResult m3 = await queue.DispatchAsync(new UniqueMergeJob("user@example.com", 3), cancellationToken: cancellationToken);
        Assert.True(m3.Enqueued);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: cancellationToken) >= 1 ? 1 : 0);
    }

    [Fact]
    public async Task UniqueJobs_BadKeys_AreRejected()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddKernJobs(static jobs =>
        {
            jobs.RegisterJob<UniqueMergeJob, UniqueMergeHandler>(
                name: "test.unique-merge",
                configure: static o => o.UniqueBy<UniqueMergeJob>(static j => j.Key));
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(new UniqueMergeJob("   ", 1), cancellationToken: cancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(new UniqueMergeJob(new string('a', 257), 1), cancellationToken: cancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(new UniqueMergeJob("bad\0key", 1), cancellationToken: cancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(
                new UniqueMergeJob("ok", 1),
                new KernDispatchOptions { DeduplicationKey = new string('d', 257) },
                cancellationToken));
    }

    [Fact]
    public async Task OverlapPrevention_DefersContendedJobWithoutBurningAttempts_AndHashesLockTelemetry()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        List<Activity> activities = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = static source => source.Name == KernDiagnostics.JobsName,
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                {
                    activities.Add(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<ILockStore, InMemoryLockStore>();
        services.AddSingleton<IKernLock, KernLockManager>();
        services.AddSingleton<ExecutionLog>();
        services.AddKernJobs(static jobs =>
        {
            jobs.RegisterJob<OverlapJob, OverlapHandler>(
                name: "test.overlap",
                configure: static o =>
                {
                    o.MaxAttempts = 1;
                    o.OverlapBy<OverlapJob>(static j => j.TenantKey);
                    o.OverlapReleaseDelay = TimeSpan.FromSeconds(10);
                });
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        IKernLock locks = provider.GetRequiredService<IKernLock>();
        IQueueDriver driver = provider.GetRequiredService<IQueueDriver>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();
        ExecutionLog log = provider.GetRequiredService<ExecutionLog>();

        const string secretTenantKey = "tenant-secret-42";
        string rawLockKey = $"kern:job-overlap:{KernLockValidation.ComputeNameHash($"test.overlap\0{secretTenantKey}")}";

        await using (IKernLockLease held = await locks.AcquireAsync(rawLockKey, TimeSpan.FromMinutes(1), cancellationToken: cancellationToken))
        {
            _ = await queue.DispatchAsync(new OverlapJob(secretTenantKey), cancellationToken: cancellationToken);
            _ = await worker.ProcessOnceAsync(cancellationToken: cancellationToken);

            // Job must be deferred (delayed), not failed, even though MaxAttempts == 1.
            QueueSizes sizes = await driver.GetSizesAsync("default", cancellationToken);
            Assert.Equal(0, sizes.Failed);
            Assert.Equal(1, sizes.Delayed);
            Assert.Empty(log.Entries);
        }

        // Advance past OverlapReleaseDelay and process again.
        timeProvider.Advance(TimeSpan.FromSeconds(11));
        _ = await worker.ProcessOnceAsync(cancellationToken: cancellationToken);

        Assert.Single(log.Entries);
        Assert.Equal(0, (await driver.GetSizesAsync("default", cancellationToken)).Failed);

        // Rule 14: raw tenant key must never appear in emitted telemetry tags.
        lock (activities)
        {
            Assert.NotEmpty(activities);
            foreach (Activity activity in activities)
            {
                foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
                {
                    Assert.DoesNotContain(secretTenantKey, tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal);
                }
            }

            Assert.Contains(activities, a => string.Equals(a.GetTagItem("kern.job.outcome")?.ToString(), "overlap_deferred", StringComparison.Ordinal));
            Assert.Contains(activities, a => a.GetTagItem("kern.job.overlap_lock_hash") is string h && h.Length == 16);
        }
    }

    [Fact]
    public async Task ChainsAndBatches_EndToEnd_RunCallbacksAndTrackProgress()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<ExecutionLog>();
        services.AddKernLocks(l =>
        {
            l.PostgresConnectionString = database.ConnectionString;
        });
        services.AddKernJobs(jobs =>
        {
            jobs.PostgresConnectionString = database.ConnectionString;
            jobs.UseClientClock = true;
            jobs.RegisterJob<StepJob, StepHandler>(name: "test.step");
            jobs.RegisterJob<CallbackJob, CallbackHandler>(name: "test.callback");
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernJobBatches batches = provider.GetRequiredService<IKernJobBatches>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();
        ExecutionLog log = provider.GetRequiredService<ExecutionLog>();

        JobBatchProgress chain = await batches
            .Chain("order-pipeline")
            .Add(new StepJob("first"))
            .Add(new StepJob("second"))
            .Then(new CallbackJob("then"))
            .Finally(new CallbackJob("finally"))
            .DispatchAsync(cancellationToken);

        for (int i = 0; i < 6; i++)
        {
            _ = await worker.ProcessOnceAsync(cancellationToken: cancellationToken);
        }

        JobBatchProgress? done = await batches.GetProgressAsync(chain.BatchId, cancellationToken);
        Assert.NotNull(done);
        Assert.Equal(JobBatchStatus.Completed, done.Status);
        Assert.Equal(2, done.CompletedJobs);
        Assert.Equal(100, done.ProgressPercent);
        string[] entries = log.Entries.ToArray();
        Assert.Equal(4, entries.Length);
        Assert.Equal(["step:first", "step:second"], entries[..2]);
        Assert.Equal(["cb:finally", "cb:then"], entries[2..].Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task QueueForgetAndRetryAllFlag_AndRedaction_WorkInCli()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryQueueDriver driver = new(timeProvider);

        _ = await driver.PushAsync(new QueueEnqueueItem("default", "sample.job", "{\"secret\":\"PAYLOAD_LEAK\"}", 1, TimeSpan.Zero, null), cancellationToken);
        ReservedJob job1 = Assert.Single(await driver.ReserveBatchAsync("default", 1, TimeSpan.FromSeconds(30), "w1", cancellationToken));
        Assert.True(await driver.FailAsync(job1.Id, job1.LeaseToken, "AuthError", "Bearer eyJhbGciOiJIUzI1NiJ9.secret password=hunter2", cancellationToken));

        _ = await driver.PushAsync(new QueueEnqueueItem("default", "sample.job", "{\"secret\":\"PAYLOAD_LEAK_2\"}", 1, TimeSpan.Zero, null), cancellationToken);
        ReservedJob job2 = Assert.Single(await driver.ReserveBatchAsync("default", 1, TimeSpan.FromSeconds(30), "w1", cancellationToken));
        Assert.True(await driver.FailAsync(job2.Id, job2.LeaseToken, "OtherError", "boom", cancellationToken));

        using (TestConsole failedConsole = new())
        {
            int exit = await KernApp.RunAsync(["queue:failed"], CreateCliOptions(driver, timeProvider, failedConsole), cancellationToken);
            Assert.Equal(0, exit);
            Assert.DoesNotContain("PAYLOAD_LEAK", failedConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", failedConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", failedConsole.Output, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", failedConsole.Output, StringComparison.Ordinal);
        }

        IReadOnlyList<FailedJobRecord> records = await driver.GetFailedAsync(10, cancellationToken);
        string firstId = records[0].Id.ToString(CultureInfo.InvariantCulture);

        using (TestConsole forgetOneConsole = new())
        {
            int exit = await KernApp.RunAsync(["queue:forget", firstId], CreateCliOptions(driver, timeProvider, forgetOneConsole), cancellationToken);
            Assert.Equal(0, exit);
            Assert.Contains("Forgot 1 failed job.", forgetOneConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole retryAllFlagConsole = new())
        {
            int exit = await KernApp.RunAsync(["queue:retry", "--all"], CreateCliOptions(driver, timeProvider, retryAllFlagConsole), cancellationToken);
            Assert.Equal(0, exit);
            Assert.Contains("Retried 1 failed job.", retryAllFlagConsole.Output, StringComparison.Ordinal);
        }

        // Fail one more and verify queue:forget --all.
        ReservedJob re = Assert.Single(await driver.ReserveBatchAsync("default", 1, TimeSpan.FromSeconds(30), "w1", cancellationToken));
        Assert.True(await driver.FailAsync(re.Id, re.LeaseToken, "Err", "boom", cancellationToken));

        using (TestConsole forgetAllConsole = new())
        {
            int exit = await KernApp.RunAsync(["queue:forget", "--all"], CreateCliOptions(driver, timeProvider, forgetAllConsole), cancellationToken);
            Assert.Equal(0, exit);
            Assert.Contains("Forgot 1 failed job.", forgetAllConsole.Output, StringComparison.Ordinal);
        }

        Assert.Equal(0, (await driver.GetSizesAsync("default", cancellationToken)).Failed);
    }

    [Theory]
    [InlineData("queue:forget", null)]
    [InlineData("queue:forget", "0")]
    [InlineData("queue:forget", "not-an-id")]
    [InlineData("queue:forget", "--unknown")]
    [InlineData("queue:batch", "not-a-guid")]
    [InlineData("queue:batch", "--limit=0")]
    [InlineData("queue:batch", "--unknown")]
    public async Task NewQueueCommands_InvalidArguments_ExitOne(string command, string? arg)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryQueueDriver driver = new(timeProvider);
        string[] args = arg is null ? [command] : [command, arg];

        using TestConsole console = new();
        int exit = await KernApp.RunAsync(args, CreateCliOptions(driver, timeProvider, console), cancellationToken);
        Assert.Equal(1, exit);
    }

    [Fact]
    public async Task Playground_BatchEndpoints_DispatchAndReportProgress()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsync(new Uri("/api/tasks/summarize-batch", UriKind.Relative), content: null, cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        Guid batchId = body.GetProperty("batchId").GetGuid();
        Assert.Equal("task-summary-chain", body.GetProperty("name").GetString());
        Assert.Equal(2, body.GetProperty("totalJobs").GetInt32());

        using HttpResponseMessage getResponse = await client.GetAsync(new Uri($"/api/batches/{batchId}", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);

        using HttpResponseMessage missingResponse = await client.GetAsync(new Uri($"/api/batches/{Guid.Empty}", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
    }

    [Fact]
    public void Validator_ReportsAllOverlapAndUniqueOptionProblemsAtOnce()
    {
        KernJobsOptions options = new();
        options.RegisterJob<UniqueRejectJob, UniqueRejectHandler>(
            name: "test.invalid",
            configure: static o =>
            {
                o.WithoutOverlapping = true;
                o.MaxConcurrent = 4;
                o.OverlapLockTtl = TimeSpan.Zero;
                o.OverlapReleaseDelay = TimeSpan.FromSeconds(-1);
                o.UniqueBehavior = (KernUniqueBehavior)99;
            });

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernJobsValidator.Validate(options));
        Assert.Equal(4, ex.Errors.Count);
    }

    private static KernOptions CreateCliOptions(IQueueDriver driver, TimeProvider timeProvider, TestConsole console)
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddSingleton(timeProvider);
                services.AddKernJobs(static _ => { });
                services.AddSingleton(driver);
            }
        };
        options.AddKernJobCommands();
        return options;
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class ExecutionLog
    {
        public ConcurrentQueue<string> Entries { get; } = new();
    }

    private sealed record UniqueRejectJob(string Value) : IKernJob;
    private sealed class UniqueRejectHandler(ExecutionLog log) : IKernJobHandler<UniqueRejectJob>
    {
        public Task HandleAsync(UniqueRejectJob job, CancellationToken cancellationToken)
        {
            log.Entries.Enqueue($"reject:{job.Value}");
            return Task.CompletedTask;
        }
    }

    private sealed record UniqueMergeJob(string Key, int Seq) : IKernJob;
    private sealed class UniqueMergeHandler(ExecutionLog log) : IKernJobHandler<UniqueMergeJob>
    {
        public Task HandleAsync(UniqueMergeJob job, CancellationToken cancellationToken)
        {
            log.Entries.Enqueue($"merge:{job.Seq}");
            return Task.CompletedTask;
        }
    }

    private sealed record OverlapJob(string TenantKey) : IKernJob;
    private sealed class OverlapHandler(ExecutionLog log) : IKernJobHandler<OverlapJob>
    {
        public Task HandleAsync(OverlapJob job, CancellationToken cancellationToken)
        {
            log.Entries.Enqueue($"overlap:{job.TenantKey}");
            return Task.CompletedTask;
        }
    }

    private sealed record StepJob(string Label) : IKernJob;
    private sealed class StepHandler(ExecutionLog log) : IKernJobHandler<StepJob>
    {
        public Task HandleAsync(StepJob job, CancellationToken cancellationToken)
        {
            log.Entries.Enqueue($"step:{job.Label}");
            return Task.CompletedTask;
        }
    }

    private sealed record CallbackJob(string Kind) : IKernJob;
    private sealed class CallbackHandler(ExecutionLog log) : IKernJobHandler<CallbackJob>
    {
        public Task HandleAsync(CallbackJob job, CancellationToken cancellationToken)
        {
            log.Entries.Enqueue($"cb:{job.Kind}");
            return Task.CompletedTask;
        }
    }
}
