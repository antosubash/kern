using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Ticks;
using Kern.Jobs.Worker;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class QueueValidationTests
{
    private const string _secretSentinel = "SuperSecretPass123!";
    private const string _payloadSecretSentinel = "SensitivePayloadToken987!";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan[] _negativeBackoff = [TimeSpan.FromSeconds(-1)];
    private static readonly string[] _statusArgs = ["queue:status"];
    private static readonly string[] _workOnceArgs = ["queue:work", "--once"];
    private static readonly string[] _failedArgs = ["queue:failed"];
    private static readonly string[] _retryAllArgs = ["queue:retry", "all"];
    private static readonly string[] _retryMissingIdArgs = ["queue:retry", "999999"];

    [Fact]
    public void Validator_CollectsAllStartupErrorsWithoutLeakingSecret()
    {
        KernJobsOptions options = new()
        {
            DefaultQueue = "Bad Queue!",
            WorkerId = "   ",
            MaxConcurrency = 0,
            BatchSize = 0,
            Lease = TimeSpan.Zero,
            Heartbeat = TimeSpan.Zero,
            ReapInterval = TimeSpan.Zero,
            IdlePollMin = TimeSpan.Zero,
            IdlePollMax = TimeSpan.FromMilliseconds(-1),
            PostgresConnectionString = $"Host=127.0.0.1;Password={_secretSentinel};InvalidSyntaxNoEquals",
        };

        options.Jobs.Add(new KernJobRegistration(
            "Bad Job",
            typeof(SampleJob),
            typeof(SampleJobHandler),
            new KernJobOptions
            {
                Queue = "Bad Job Queue",
                MaxAttempts = 0,
                Backoff = _negativeBackoff,
                Timeout = TimeSpan.Zero,
            }));
        options.Jobs.Add(new KernJobRegistration(
            "dup:job",
            typeof(SampleJob),
            typeof(SampleJobHandler),
            new KernJobOptions()));
        options.Jobs.Add(new KernJobRegistration(
            "dup:job",
            typeof(SecondJob),
            typeof(SecondJobHandler),
            new KernJobOptions()));

        options.Ticks.Add(new KernTick
        {
            Name = "Bad Tick",
            Every = TimeSpan.Zero,
            ExecuteAsync = null!,
        });

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernJobsValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("DefaultQueue", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("WorkerId", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("MaxConcurrency", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("BatchSize", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Lease must be greater than zero", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Heartbeat must be greater than zero", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ReapInterval", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("IdlePollMin", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("IdlePollMax", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ConnectionString is not a valid Npgsql connection string", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Jobs[0].Name", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Jobs[0].Options.MaxAttempts", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Jobs[0].Options.Queue", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Jobs[0].Options.Backoff[0]", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Jobs[0].Options.Timeout", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Jobs[1].JobType", StringComparison.Ordinal) && e.Contains("more than once", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Jobs[2].Name", StringComparison.Ordinal) && e.Contains("duplicated", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Ticks[0].Name", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Ticks[0].Every", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Ticks[0].ExecuteAsync", StringComparison.Ordinal));

        Assert.DoesNotContain(_secretSentinel, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(exception.Errors, static e => e.Contains(_secretSentinel, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(10, 15)]
    public void Validator_RejectsHeartbeatGreaterThanOrEqualToLease(int leaseSeconds, int heartbeatSeconds)
    {
        KernJobsOptions options = new()
        {
            Lease = TimeSpan.FromSeconds(leaseSeconds),
            Heartbeat = TimeSpan.FromSeconds(heartbeatSeconds),
        };

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernJobsValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("Heartbeat must be less than Lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DispatchAsync_RefusesUnregisteredJobType()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernJobsOptions options = new();
        options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");

        KernQueue queue = new(new InMemoryQueueDriver(new FakeTimeProvider(_fixedNow)), new KernJobRegistry(options), options);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => queue.DispatchAsync(new UnregisteredJob("nope"), cancellationToken: cancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Bad Queue")]
    [InlineData("1queue")]
    public async Task DispatchAsync_RefusesInvalidQueueOverride(string queueName)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernJobsOptions options = new();
        options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");

        KernQueue queue = new(new InMemoryQueueDriver(new FakeTimeProvider(_fixedNow)), new KernJobRegistry(options), options);

        await Assert.ThrowsAsync<ArgumentException>(
            () => queue.DispatchAsync(
                new SampleJob("msg"),
                new KernDispatchOptions { Queue = queueName },
                cancellationToken));
    }

    [Fact]
    public async Task DispatchAsync_RefusesNegativeDelay()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernJobsOptions options = new();
        options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");

        KernQueue queue = new(new InMemoryQueueDriver(new FakeTimeProvider(_fixedNow)), new KernJobRegistry(options), options);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => queue.DispatchAsync(
                new SampleJob("msg"),
                new KernDispatchOptions { Delay = TimeSpan.FromMilliseconds(-1) },
                cancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task DispatchAsync_RefusesWhitespaceDeduplicationKey(string deduplicationKey)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernJobsOptions options = new();
        options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");

        KernQueue queue = new(new InMemoryQueueDriver(new FakeTimeProvider(_fixedNow)), new KernJobRegistry(options), options);

        await Assert.ThrowsAsync<ArgumentException>(
            () => queue.DispatchAsync(
                new SampleJob("msg"),
                new KernDispatchOptions { DeduplicationKey = deduplicationKey },
                cancellationToken));
    }

    [Theory]
    [InlineData("{not-valid-json-" + _payloadSecretSentinel)]
    [InlineData("{\"message\":\"ok\",\"unexpectedSecret\":\"" + _payloadSecretSentinel + "\"}")]
    public async Task Worker_InvalidOrUnknownFieldPayload_FailsImmediatelyWithoutLeakingPayload(string payloadJson)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryQueueDriver driver = new(timeProvider);

        KernJobsOptions options = new();
        options.RegisterJob<SampleJob, SampleJobHandler>("sample.job");
        KernJobRegistry registry = new(options);

        ServiceCollection services = new();
        services.AddSingleton<MessageRecorder>();
        services.AddScoped<IKernJobHandler<SampleJob>, SampleJobHandler>();
        await using ServiceProvider provider = services.BuildServiceProvider();

        _ = await driver.PushAsync(
            new QueueEnqueueItem("default", "sample.job", payloadJson, 5, TimeSpan.Zero, null),
            cancellationToken);

        KernQueueWorker worker = new(
            driver,
            registry,
            options,
            provider.GetRequiredService<IServiceScopeFactory>(),
            timeProvider,
            NullLogger<KernQueueWorker>.Instance);

        int processed = await worker.ProcessOnceAsync("default", cancellationToken);
        Assert.Equal(1, processed);

        QueueSizes sizes = await driver.GetSizesAsync("default", cancellationToken);
        Assert.Equal(0, sizes.Pending);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(1, sizes.Failed);

        FailedJobRecord failed = Assert.Single(await driver.GetFailedAsync(10, cancellationToken));
        Assert.Equal(1, failed.Attempts);
        Assert.Equal(nameof(JsonException), failed.ExceptionType);
        Assert.Equal("Job payload could not be deserialized.", failed.ExceptionMessage);
        Assert.DoesNotContain(_payloadSecretSentinel, failed.ExceptionMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("unexpectedSecret", failed.ExceptionMessage, StringComparison.Ordinal);
        Assert.Empty(provider.GetRequiredService<MessageRecorder>().Messages);
    }

    [Fact]
    public async Task TickHostedService_ExecutesPeriodicTickAndShutdownTick()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        TaskCompletionSource periodicRan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int periodicCount = 0;
        int shutdownCount = 0;

        KernJobsOptions options = new();
        options.Ticks.Add(new KernTick
        {
            Name = "periodic.tick",
            Every = TimeSpan.FromSeconds(10),
            RunOnShutdown = false,
            ExecuteAsync = (_, _) =>
            {
                Interlocked.Increment(ref periodicCount);
                periodicRan.TrySetResult();
                return Task.CompletedTask;
            },
        });
        options.Ticks.Add(new KernTick
        {
            Name = "shutdown.tick",
            Every = TimeSpan.FromHours(1),
            RunOnShutdown = true,
            ExecuteAsync = (_, _) =>
            {
                Interlocked.Increment(ref shutdownCount);
                return Task.CompletedTask;
            },
        });

        ServiceCollection services = new();
        await using ServiceProvider provider = services.BuildServiceProvider();

        using KernTickHostedService hostedService = new(
            options,
            provider.GetRequiredService<IServiceScopeFactory>(),
            timeProvider,
            NullLogger<KernTickHostedService>.Instance);

        await hostedService.StartAsync(cancellationToken);

        Assert.Equal(0, Volatile.Read(ref periodicCount));
        Assert.Equal(0, Volatile.Read(ref shutdownCount));

        for (int attempt = 0; attempt < 50 && !periodicRan.Task.IsCompleted; attempt++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(10));
            await Task.WhenAny(periodicRan.Task, Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken));
        }

        await periodicRan.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        Assert.Equal(1, Volatile.Read(ref periodicCount));
        Assert.Equal(0, Volatile.Read(ref shutdownCount));

        await hostedService.StopAsync(cancellationToken);

        Assert.Equal(1, Volatile.Read(ref shutdownCount));
    }

    [Fact]
    public async Task QueueCommands_StatusWorkFailedAndRetryLifecycle()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryQueueDriver driver = new(timeProvider);
        MessageRecorder recorder = new();

        using (TestConsole emptyFailedConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _failedArgs,
                CreateCommandOptions(driver, recorder, timeProvider, emptyFailedConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("No failed jobs found.", emptyFailedConsole.Output, StringComparison.Ordinal);
        }

        _ = await driver.PushAsync(
            new QueueEnqueueItem("default", "sample.job", "{\"message\":\"hello-cli\"}", 3, TimeSpan.Zero, null),
            cancellationToken);

        using (TestConsole statusConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _statusArgs,
                CreateCommandOptions(driver, recorder, timeProvider, statusConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("default", statusConsole.Output, StringComparison.Ordinal);
            Assert.Contains("1", statusConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole workConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _workOnceArgs,
                CreateCommandOptions(driver, recorder, timeProvider, workConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("Processed 1 job from 'default'.", workConsole.Output, StringComparison.Ordinal);
            Assert.Equal("hello-cli", Assert.Single(recorder.Messages));
        }

        // Seed two failed jobs: one via unregistered job processed by queue:work --once, one via driver.
        _ = await driver.PushAsync(
            new QueueEnqueueItem("default", "unknown.job", "{}", 1, TimeSpan.Zero, null),
            cancellationToken);

        using (TestConsole failWorkConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _workOnceArgs,
                CreateCommandOptions(driver, recorder, timeProvider, failWorkConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
        }

        _ = await driver.PushAsync(
            new QueueEnqueueItem("other", "sample.job", "{\"message\":\"failed-two\"}", 1, TimeSpan.Zero, null),
            cancellationToken);
        ReservedJob reserved = Assert.Single(await driver.ReserveBatchAsync("other", 1, TimeSpan.FromSeconds(30), "test", cancellationToken));
        Assert.True(await driver.FailAsync(reserved.Id, reserved.LeaseToken, "TestFailure", "boom", cancellationToken));

        IReadOnlyList<FailedJobRecord> failedRecords = await driver.GetFailedAsync(10, cancellationToken);
        Assert.Equal(2, failedRecords.Count);

        using (TestConsole failedConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _failedArgs,
                CreateCommandOptions(driver, recorder, timeProvider, failedConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("UnregisteredJobException", failedConsole.Output, StringComparison.Ordinal);
            Assert.Contains("TestFailure", failedConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole missingRetryConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _retryMissingIdArgs,
                CreateCommandOptions(driver, recorder, timeProvider, missingRetryConsole),
                cancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Contains("was not found", missingRetryConsole.Output, StringComparison.Ordinal);
        }

        string singleRetryId = failedRecords[0].Id.ToString(CultureInfo.InvariantCulture);
        using (TestConsole retryOneConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["queue:retry", singleRetryId],
                CreateCommandOptions(driver, recorder, timeProvider, retryOneConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("Retried 1 failed job.", retryOneConsole.Output, StringComparison.Ordinal);
        }

        // Fail one more job so retry all covers two failed jobs.
        _ = await driver.PushAsync(
            new QueueEnqueueItem("other", "sample.job", "{\"message\":\"failed-three\"}", 1, TimeSpan.Zero, null),
            cancellationToken);
        ReservedJob reservedAgain = Assert.Single(await driver.ReserveBatchAsync("other", 1, TimeSpan.FromSeconds(30), "test", cancellationToken));
        Assert.True(await driver.FailAsync(reservedAgain.Id, reservedAgain.LeaseToken, "TestFailure", "boom-again", cancellationToken));

        using (TestConsole retryAllConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _retryAllArgs,
                CreateCommandOptions(driver, recorder, timeProvider, retryAllConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("Retried 2 failed jobs.", retryAllConsole.Output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("queue:status", "--unknown")]
    [InlineData("queue:status", "--queue=BAD QUEUE")]
    [InlineData("queue:work", "--unknown")]
    [InlineData("queue:work", "--concurrency=0")]
    [InlineData("queue:work", "--batch=0")]
    [InlineData("queue:work", "--once=true")]
    [InlineData("queue:failed", "--unknown")]
    [InlineData("queue:failed", "--limit=0")]
    [InlineData("queue:retry", null)]
    [InlineData("queue:retry", "not-an-id")]
    [InlineData("queue:retry", "--unknown")]
    public async Task QueueCommands_InvalidFlagsOrArguments_ExitOne(string command, string? argument)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryQueueDriver driver = new(timeProvider);
        MessageRecorder recorder = new();
        string[] args = argument is null ? [command] : [command, argument];

        using TestConsole console = CreateConsole();
        int exitCode = await KernApp.RunAsync(
            args,
            CreateCommandOptions(driver, recorder, timeProvider, console),
            cancellationToken);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task Playground_PostApiTasks_DispatchesAuditJobRecordedByWorker()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        string uniqueTitle = $"Audit task {Guid.NewGuid():N}"[..28];
        CreateTaskRequest request = new()
        {
            Title = uniqueTitle,
            Notes = "Verify job dispatch",
        };

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            request,
            cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        TaskItem? created = await response.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
        Assert.NotNull(created);
        Assert.Equal(uniqueTitle, created.Title);

        KernQueueWorker worker = factory.Services.GetRequiredService<KernQueueWorker>();
        int processed = await worker.ProcessOnceAsync(cancellationToken: cancellationToken);
        Assert.True(processed >= 1);

        ITaskAuditLog auditLog = factory.Services.GetRequiredService<ITaskAuditLog>();
        Assert.Contains(
            auditLog.GetEntries(),
            entry => entry.TaskId == created.Id && string.Equals(entry.Title, uniqueTitle, StringComparison.Ordinal));
    }

    private static KernOptions CreateCommandOptions(
        IQueueDriver driver,
        MessageRecorder recorder,
        TimeProvider timeProvider,
        TestConsole console)
    {
        KernOptions options = new()
        {
            AppName = "Kern Jobs Validation Tests",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddSingleton(timeProvider);
                services.AddSingleton(recorder);
                services.AddKernJobs(static jobs =>
                {
                    jobs.RegisterJob<SampleJob, SampleJobHandler>("sample.job");
                });
                services.AddSingleton(driver);
            },
        };

        options.AddKernJobCommands();
        return options;
    }

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(200);
        return console;
    }

    private sealed record SampleJob(string Message) : IKernJob;

    private sealed record SecondJob(string Message) : IKernJob;

    private sealed record UnregisteredJob(string Message) : IKernJob;

    private sealed class MessageRecorder
    {
        private readonly Lock _gate = new();
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_gate)
                {
                    return [.. _messages];
                }
            }
        }

        public void Add(string message)
        {
            lock (_gate)
            {
                _messages.Add(message);
            }
        }
    }

    private sealed class SampleJobHandler : IKernJobHandler<SampleJob>
    {
        private readonly MessageRecorder _recorder;

        public SampleJobHandler(MessageRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(SampleJob job, CancellationToken cancellationToken)
        {
            _recorder.Add(job.Message);
            return Task.CompletedTask;
        }
    }

    private sealed class SecondJobHandler : IKernJobHandler<SecondJob>
    {
        public Task HandleAsync(SecondJob job, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
