using System.Collections.Concurrent;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Middleware;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class QueueErgonomicsTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Middleware_ExecutesInRegistrationOrder_WithScopedContext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ExecutionLog log = new();

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton(log);
        services.AddLogging();
        services.AddKernJobs(options =>
        {
            options.RegisterJob<SampleJob, SampleJobHandler>("sample.job", static j => j.MaxAttempts = 4);
            options.UseMiddleware<FirstMiddleware>();
            options.UseMiddleware<SecondMiddleware>();
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        QueueEnqueueResult enqueued = await queue.DispatchAsync(new SampleJob("hello"), cancellationToken: ct);
        Assert.True(enqueued.Enqueued);

        int processed = await worker.ProcessOnceAsync(cancellationToken: ct);
        Assert.Equal(1, processed);

        Assert.Equal(
            [
                "first:before:sample.job:default:1/4:hello",
                "second:before:sample.job:hello",
                "handler:hello",
                "second:after:sample.job:hello",
                "first:after:sample.job:hello",
            ],
            log.Entries);
    }

    [Fact]
    public async Task Middleware_ShortCircuit_SkipsInnerMiddlewareAndHandler()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ExecutionLog log = new();

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton(log);
        services.AddLogging();
        services.AddKernJobs(options =>
        {
            options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");
            options.UseMiddleware<ShortCircuitMiddleware>();
            options.UseMiddleware<SecondMiddleware>();
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        IQueueDriver driver = provider.GetRequiredService<IQueueDriver>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        _ = await queue.DispatchAsync(new SampleJob("skip-me"), cancellationToken: ct);
        int processed = await worker.ProcessOnceAsync(cancellationToken: ct);
        Assert.Equal(1, processed);

        Assert.Equal(["short-circuit:skip-me"], log.Entries);

        QueueSizes sizes = await driver.GetSizesAsync("default", ct);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);
    }

    [Fact]
    public async Task Middleware_PropagatesExceptions_ToWorkerSettlement()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ExecutionLog log = new();

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton(log);
        services.AddLogging();
        services.AddKernJobs(options =>
        {
            options.RegisterJob<FailingJob, FailingJobHandler>("failing.job", static j => j.MaxAttempts = 1);
            options.UseMiddleware<ObservingMiddleware>();
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        IQueueDriver driver = provider.GetRequiredService<IQueueDriver>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        _ = await queue.DispatchAsync(new FailingJob("boom"), cancellationToken: ct);
        int processed = await worker.ProcessOnceAsync(cancellationToken: ct);
        Assert.Equal(1, processed);

        Assert.Equal(["observe:before", "observe:caught:InvalidOperationException"], log.Entries);

        IReadOnlyList<FailedJobRecord> failed = await driver.GetFailedAsync(10, ct);
        FailedJobRecord record = Assert.Single(failed);
        Assert.Equal("failing.job", record.JobType);
        Assert.Equal("InvalidOperationException", record.ExceptionType);
    }

    [Fact]
    public async Task Debounce_SlidesWindowAndReplacesPendingPayload()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ExecutionLog log = new();

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton(log);
        services.AddLogging();
        services.AddKernJobs(options =>
        {
            options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        KernDispatchOptions debounce = new()
        {
            DebounceKey = "user:42:reindex",
            DebounceWindow = TimeSpan.FromSeconds(10),
        };

        QueueEnqueueResult first = await queue.DispatchAsync(new SampleJob("v1"), debounce, ct);
        Assert.True(first.Enqueued);
        Assert.NotNull(first.JobId);

        // Advance 6s (still inside the 10s window) and dispatch updated payload.
        timeProvider.Advance(TimeSpan.FromSeconds(6));
        QueueEnqueueResult second = await queue.DispatchAsync(new SampleJob("v2"), debounce, ct);
        Assert.True(second.Enqueued);
        Assert.Equal(first.JobId, second.JobId);

        // At t=11s (past original 10s window, but only 5s after second dispatch), job must still be delayed.
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Empty(log.Entries);

        // At t=17s (past sliding 10s window from second dispatch), only latest payload "v2" runs once.
        timeProvider.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(["handler:v2"], log.Entries);
    }

    [Fact]
    public async Task Debounce_DifferentKeysRunIndependently()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ExecutionLog log = new();

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton(log);
        services.AddLogging();
        services.AddKernJobs(options =>
        {
            options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        _ = await queue.DispatchAsync(
            new SampleJob("alpha"),
            new KernDispatchOptions { DebounceKey = "key-a", DebounceWindow = TimeSpan.FromSeconds(5) },
            ct);
        _ = await queue.DispatchAsync(
            new SampleJob("beta"),
            new KernDispatchOptions { DebounceKey = "key-b", DebounceWindow = TimeSpan.FromSeconds(5) },
            ct);

        timeProvider.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(2, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Contains("handler:alpha", log.Entries);
        Assert.Contains("handler:beta", log.Entries);
    }

    [Fact]
    public async Task Debounce_RejectsInvalidAndConflictingOptions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryQueueDriver driver = new(timeProvider);
        KernJobsOptions options = new();
        options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");
        KernJobRegistry registry = new(options);
        KernQueue queue = new(driver, registry, options);

        // Key without window
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(new SampleJob("x"), new KernDispatchOptions { DebounceKey = "k" }, ct));

        // Window without key
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(
                new SampleJob("x"),
                new KernDispatchOptions { DebounceWindow = TimeSpan.FromSeconds(5) },
                ct));

        // Zero or negative window
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            queue.DispatchAsync(
                new SampleJob("x"),
                new KernDispatchOptions { DebounceKey = "k", DebounceWindow = TimeSpan.Zero },
                ct));
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            queue.DispatchAsync(
                new SampleJob("x"),
                new KernDispatchOptions { DebounceKey = "k", DebounceWindow = TimeSpan.FromSeconds(-1) },
                ct));

        // Blank, too long, or control-char key
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(
                new SampleJob("x"),
                new KernDispatchOptions { DebounceKey = "   ", DebounceWindow = TimeSpan.FromSeconds(5) },
                ct));
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(
                new SampleJob("x"),
                new KernDispatchOptions { DebounceKey = new string('a', 257), DebounceWindow = TimeSpan.FromSeconds(5) },
                ct));
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(
                new SampleJob("x"),
                new KernDispatchOptions { DebounceKey = "bad\nkey", DebounceWindow = TimeSpan.FromSeconds(5) },
                ct));

        // Conflicting DeduplicationKey + DebounceKey
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(
                new SampleJob("x"),
                new KernDispatchOptions
                {
                    DeduplicationKey = "dedup-1",
                    DebounceKey = "debounce-1",
                    DebounceWindow = TimeSpan.FromSeconds(5),
                },
                ct));

        // Conflicting Delay + DebounceWindow
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            queue.DispatchAsync(
                new SampleJob("x"),
                new KernDispatchOptions
                {
                    Delay = TimeSpan.FromSeconds(1),
                    DebounceKey = "debounce-1",
                    DebounceWindow = TimeSpan.FromSeconds(5),
                },
                ct));
    }

    private sealed record SampleJob(string Message) : IKernJob;

    private sealed record FailingJob(string Reason) : IKernJob;

    private sealed class ExecutionLog
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public IReadOnlyList<string> Entries => [.. _entries];

        public void Add(string entry) => _entries.Enqueue(entry);
    }

    private sealed class SampleJobHandler(ExecutionLog log) : IKernJobHandler<SampleJob>
    {
        public Task HandleAsync(SampleJob job, CancellationToken cancellationToken)
        {
            log.Add($"handler:{job.Message}");
            return Task.CompletedTask;
        }
    }

    private sealed class FailingJobHandler : IKernJobHandler<FailingJob>
    {
        public Task HandleAsync(FailingJob job, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(job.Reason);
    }

    private sealed class FirstMiddleware(ExecutionLog log) : IKernJobMiddleware
    {
        public async Task InvokeAsync(
            KernJobMiddlewareContext context,
            Func<CancellationToken, Task> next,
            CancellationToken cancellationToken)
        {
            SampleJob job = (SampleJob)context.Job;
            log.Add($"first:before:{context.JobName}:{context.Queue}:{context.Attempt}/{context.MaxAttempts}:{job.Message}");
            await next(cancellationToken);
            log.Add($"first:after:{context.JobName}:{job.Message}");
        }
    }

    private sealed class SecondMiddleware(ExecutionLog log) : IKernJobMiddleware
    {
        public async Task InvokeAsync(
            KernJobMiddlewareContext context,
            Func<CancellationToken, Task> next,
            CancellationToken cancellationToken)
        {
            SampleJob job = (SampleJob)context.Job;
            log.Add($"second:before:{context.JobName}:{job.Message}");
            await next(cancellationToken);
            log.Add($"second:after:{context.JobName}:{job.Message}");
        }
    }

    private sealed class ShortCircuitMiddleware(ExecutionLog log) : IKernJobMiddleware
    {
        public Task InvokeAsync(
            KernJobMiddlewareContext context,
            Func<CancellationToken, Task> next,
            CancellationToken cancellationToken)
        {
            SampleJob job = (SampleJob)context.Job;
            log.Add($"short-circuit:{job.Message}");
            return Task.CompletedTask;
        }
    }

    private sealed class ObservingMiddleware(ExecutionLog log) : IKernJobMiddleware
    {
        public async Task InvokeAsync(
            KernJobMiddlewareContext context,
            Func<CancellationToken, Task> next,
            CancellationToken cancellationToken)
        {
            log.Add("observe:before");
            try
            {
                await next(cancellationToken);
            }
            catch (Exception ex)
            {
                log.Add($"observe:caught:{ex.GetType().Name}");
                throw;
            }
        }
    }
}
