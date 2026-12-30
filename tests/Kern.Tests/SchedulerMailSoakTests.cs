using System.Globalization;
using Kern.Core;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Scheduling;
using Kern.Jobs.Worker;
using Kern.Mail;
using Kern.Mail.Transports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

[Collection(SoakTestGroup.Name)]
[Trait("Category", "Soak")]
public sealed class SchedulerMailSoakTests
{
    [Fact]
    public async Task MultipleSchedulerNodes_RacingConcurrentCronSlots_EnqueueEachSlotExactlyOnce()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const int nodeCount = 6;
        const int scheduleCount = 3;
        const int slotCount = 12;
        const int expectedTotalSlots = scheduleCount * slotCount;

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            SoakTestHarness.GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        string pooledConnectionString = SoakTestHarness.WithPooling(database.ConnectionString, maxPoolSize: 8);
        FakeTimeProvider timeProvider = new(SoakTestHarness.FixedNow);
        SoakJobTracker tracker = new(expectedTotalSlots);
        ServiceProvider[] nodes = new ServiceProvider[nodeCount];

        try
        {
            for (int i = 0; i < nodeCount; i++)
            {
                ServiceCollection services = new();
                services.AddLogging();
                services.AddSingleton<TimeProvider>(timeProvider);
                services.AddSingleton(tracker);
                services.AddKernJobs(jobs =>
                {
                    jobs.PostgresConnectionString = pooledConnectionString;
                    jobs.UseClientClock = true;
                    jobs.WorkerId = $"sched-soak-{i}";
                    jobs.BatchSize = 16;
                    jobs.MaxConcurrency = 4;
                    jobs.IdlePollMin = TimeSpan.FromMilliseconds(10);
                    jobs.IdlePollMax = TimeSpan.FromMilliseconds(50);
                    jobs.RegisterJob<ScheduledSoakJob, ScheduledSoakHandler>(name: "soak.scheduled");

                    for (int s = 0; s < scheduleCount; s++)
                    {
                        int scheduleIndex = s;
                        jobs.Schedule<ScheduledSoakJob>(
                            name: $"soak.schedule.{scheduleIndex}",
                            cronExpression: "*/5 * * * *",
                            factory: sp =>
                            {
                                long minuteIndex =
                                    (sp.GetRequiredService<TimeProvider>().GetUtcNow() - SoakTestHarness.FixedNow).Ticks /
                                    TimeSpan.FromMinutes(5).Ticks;
                                int slotId = (int)(((minuteIndex - 1) * scheduleCount) + scheduleIndex);
                                return new ScheduledSoakJob(slotId);
                            },
                            timeZone: "UTC");
                    }
                });

                nodes[i] = services.BuildServiceProvider();
            }

            await nodes[0].GetRequiredService<IQueueDriver>().EnsureSchemaAsync(cancellationToken);
            await Task.WhenAll(nodes.Select(n => n.GetRequiredService<IKernScheduler>().SyncAsync(cancellationToken)));

            int totalEnqueued = 0;
            for (int slot = 0; slot < slotCount; slot++)
            {
                timeProvider.Advance(TimeSpan.FromMinutes(5));

                // All 6 nodes race twice on the same slot concurrently.
                int[] counts = await Task.WhenAll(nodes.SelectMany(node => new[]
                {
                    Task.Run(() => node.GetRequiredService<IKernScheduler>().TickOnceAsync(cancellationToken), cancellationToken),
                    Task.Run(() => node.GetRequiredService<IKernScheduler>().TickOnceAsync(cancellationToken), cancellationToken),
                }));

                int slotEnqueued = counts.Sum();
                Assert.Equal(scheduleCount, slotEnqueued);
                totalEnqueued += slotEnqueued;
            }

            Assert.Equal(expectedTotalSlots, totalEnqueued);

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

            Task[] workers = nodes.Take(3)
                .Select(n => n.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token))
                .ToArray();

            try
            {
                await SoakTestHarness.WaitForAllJobsAsync(tracker, expectedTotalSlots, workers, timeoutCts.Token);
                await SoakTestHarness.WaitForEmptyQueueAsync(
                    nodes[0].GetRequiredService<IQueueDriver>(),
                    workers,
                    timeoutCts.Token);
            }
            finally
            {
                await workerCts.CancelAsync();
                await Task.WhenAll(workers);
            }

            (int missing, int duplicates) = tracker.VerifyCounts();
            Assert.Equal(0, missing);
            Assert.Equal(0, duplicates);

            SoakTestHarness.Log(string.Create(
                CultureInfo.InvariantCulture,
                $"[soak:scheduler] nodes={nodeCount} schedules={scheduleCount} slots={slotCount} enqueued={totalEnqueued} duplicates={duplicates}"));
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
    public async Task QueuedSendMailJob_TransientTransportFailures_RetriesAndDeliversExactlyOnce()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const int retryableMessages = 20;
        const int transientFailuresPerMessage = 2;

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            SoakTestHarness.GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        InMemoryMailTransport innerTransport = new();
        FlakyMailTransport flakyTransport = new(innerTransport, failuresBeforeSuccess: transientFailuresPerMessage);

        KernOptions options = new()
        {
            AppName = "Mail Soak Test",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        string pooledConnectionString = SoakTestHarness.WithPooling(database.ConnectionString, maxPoolSize: 8);
        options.Packages.Add(new KernJobsPackage(jobs =>
        {
            jobs.PostgresConnectionString = pooledConnectionString;
            jobs.MaxConcurrency = 4;
            jobs.BatchSize = 16;
            jobs.IdlePollMin = TimeSpan.FromMilliseconds(10);
            jobs.IdlePollMax = TimeSpan.FromMilliseconds(50);
        }));
        options.Packages.Add(new KernMailPackage(mail =>
        {
            mail.DefaultFrom = new KernMailAddress("noreply@example.com", "Kern Soak");
            mail.MaxAttempts = 3;
            mail.Backoff = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];
            mail.TransportFactory = _ => flakyTransport;
        }));

        await using WebApplication app = KernApp.Build([], options);
        IQueueDriver driver = app.Services.GetRequiredService<IQueueDriver>();
        await driver.EnsureSchemaAsync(cancellationToken);

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            IKernMailer mailer = scope.ServiceProvider.GetRequiredService<IKernMailer>();
            for (int i = 0; i < retryableMessages; i++)
            {
                QueueEnqueueResult queued = await mailer.SendAsync(
                    new KernMailMessage
                    {
                        To = [new KernMailAddress($"recipient-{i}@example.com")],
                        Subject = $"Soak Retry #{i}",
                        TextBody = $"Body for soak message {i}.",
                    },
                    cancellationToken: cancellationToken);
                Assert.True(queued.Enqueued);
            }

            flakyTransport.SetPermanentFailure("Soak Permanent Failure");
            QueueEnqueueResult failingQueued = await mailer.SendAsync(
                new KernMailMessage
                {
                    To = [new KernMailAddress("deadletter@example.com")],
                    Subject = "Soak Permanent Failure",
                    TextBody = "Should land in kern_failed_jobs.",
                },
                cancellationToken: cancellationToken);
            Assert.True(failingQueued.Enqueued);
        }

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
        using CancellationTokenSource workerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

        Task workerTask = app.Services.GetRequiredService<KernQueueWorker>().RunAsync(cancellationToken: workerCts.Token);
        try
        {
            while (true)
            {
                SoakTestHarness.ThrowIfAnyFaulted([workerTask]);
                QueueSizes current = await driver.GetSizesAsync(SoakTestHarness.DefaultQueue, timeoutCts.Token);
                if (current.Pending == 0 && current.Delayed == 0 && current.Reserved == 0 && current.Failed == 1)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), timeoutCts.Token);
            }
        }
        finally
        {
            await workerCts.CancelAsync();
            await workerTask;
        }

        Assert.Equal(retryableMessages, innerTransport.SentMessages.Count);
        for (int i = 0; i < retryableMessages; i++)
        {
            string expectedSubject = $"Soak Retry #{i}";
            int deliveredCount = innerTransport.SentMessages.Count(m => m.Subject == expectedSubject);
            Assert.Equal(1, deliveredCount);
            Assert.Equal(transientFailuresPerMessage + 1, flakyTransport.GetAttemptCount(expectedSubject));
        }

        Assert.DoesNotContain(innerTransport.SentMessages, static m => m.Subject == "Soak Permanent Failure");
        Assert.Equal(3, flakyTransport.GetAttemptCount("Soak Permanent Failure"));

        IReadOnlyList<FailedJobRecord> failed = await driver.GetFailedAsync(10, cancellationToken);
        FailedJobRecord deadLetter = Assert.Single(failed);
        Assert.Equal(SendMailJobHandler.JobName, deadLetter.JobType);
        Assert.Equal(3, deadLetter.Attempts);

        SoakTestHarness.Log(string.Create(
            CultureInfo.InvariantCulture,
            $"[soak:mail] retryable={retryableMessages} delivered={innerTransport.SentMessages.Count} deadLettered={failed.Count} transientFailuresPerMsg={transientFailuresPerMessage}"));
    }
}
