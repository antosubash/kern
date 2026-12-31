using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using Kern.Auth;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Core.Notifications;
using Kern.Data.Notifications;
using Kern.Data.Notifications.Outbox;
using Kern.Data.Outbox;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Worker;
using Kern.Mail;
using Kern.Mail.Transports;
using Kern.Playground.Bootstrap;
using Kern.Playground.Models;
using Kern.Realtime;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Kern.Tests;

public sealed class NotificationDeliveryAndSecurityTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ThreeChannelDelivery_ViaJobsQueue_AndPreferenceOptOut()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        await using WebApplication app = BuildNotificationHost(timeProvider, postgresUrl: null);
        await app.StartAsync(ct);

        IRealtimeBackplane backplane = app.Services.GetRequiredService<IRealtimeBackplane>();
        InMemoryMailTransport mailTransport = app.Services.GetRequiredService<InMemoryMailTransport>();
        INotificationStore store = app.Services.GetRequiredService<INotificationStore>();
        KernQueueWorker worker = app.Services.GetRequiredService<KernQueueWorker>();

        ConcurrentQueue<RealtimeMessage> receivedRealtime = new();
        TaskCompletionSource<RealtimeMessage> firstRealtime = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using IAsyncDisposable sub = await backplane.SubscribeAsync(
            (msg, _) =>
            {
                receivedRealtime.Enqueue(msg);
                firstRealtime.TrySetResult(msg);
                return ValueTask.CompletedTask;
            },
            ct);

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            IKernNotifier notifier = scope.ServiceProvider.GetRequiredService<IKernNotifier>();
            NotificationDispatchResult queued = await notifier.SendAsync(
                new NotificationRecipient("user-1", "user1@example.com", "User One"),
                new TestNotification("task.assigned", "Task Assigned", "You were assigned task #1."),
                cancellationToken: ct);

            Assert.Equal(3, queued.Channels.Count);
            Assert.All(queued.Channels, static c => Assert.Equal(NotificationDeliveryStatus.Queued, c.Status));
        }

        // Before worker drains jobs, nothing has been delivered yet.
        Assert.Equal(0, await store.GetUnreadCountAsync("user-1", ct));
        Assert.Empty(mailTransport.SentMessages);
        Assert.Empty(receivedRealtime);

        Assert.Equal(3, await DrainQueueAsync(worker, ct));
        Assert.Equal(1, await store.GetUnreadCountAsync("user-1", ct));
        KernMailMessage sentMail = Assert.Single(mailTransport.SentMessages);
        Assert.Equal("Task Assigned", sentMail.Subject);
        RealtimeMessage rt = await firstRealtime.Task.WaitAsync(_timeout, ct);
        Assert.Single(receivedRealtime);
        Assert.Equal("users:user-1", rt.Channel);
        Assert.Equal("notification", rt.Event);

        // Opt out of mail before enqueue -> skipped immediately at SendAsync.
        _ = await store.SetPreferenceAsync("user-1", KernNotificationDefaults.MailChannel, enabled: false, ct);
        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            IKernNotifier notifier = scope.ServiceProvider.GetRequiredService<IKernNotifier>();
            NotificationDispatchResult optedOut = await notifier.SendAsync(
                new NotificationRecipient("user-1", "user1@example.com", "User One"),
                new TestNotification("task.assigned", "Second", "Second task"),
                cancellationToken: ct);

            NotificationChannelResult mailResult = Assert.Single(
                optedOut.Channels,
                static c => c.Channel == KernNotificationDefaults.MailChannel);
            Assert.Equal(NotificationDeliveryStatus.SkippedOptOut, mailResult.Status);
        }

        // Opt out of realtime AFTER enqueue, BEFORE worker runs -> worker skips it too.
        _ = await store.SetPreferenceAsync("user-1", KernNotificationDefaults.RealtimeChannel, enabled: false, ct);
        Assert.Equal(2, await DrainQueueAsync(worker, ct));
        Assert.Equal(2, await store.GetUnreadCountAsync("user-1", ct));
        Assert.Single(mailTransport.SentMessages);
        Assert.Single(receivedRealtime);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task UnknownChannel_AndMissingEmail_AreRejectedLoudly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        await using WebApplication app = BuildNotificationHost(timeProvider, postgresUrl: null);
        await app.StartAsync(ct);

        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        IKernNotifier notifier = scope.ServiceProvider.GetRequiredService<IKernNotifier>();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            notifier.SendNowAsync(
                new NotificationRecipient("user-1", "user1@example.com"),
                new TestNotification("task.assigned", "Title", "Body", ["sms"]),
                ct));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            notifier.SendNowAsync(
                new NotificationRecipient("user-1", email: null),
                new TestNotification("task.assigned", "Title", "Body", ["mail"]),
                ct));

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task OutboxRollback_PreventsAllThreeChannelDeliveries_CommitDelivers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);
        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        await using WebApplication app = BuildNotificationHost(timeProvider, database.ConnectionString);
        await app.StartAsync(ct);

        IKernOutbox outbox = app.Services.GetRequiredService<IKernOutbox>();
        KernOutboxRelayService relay = app.Services.GetRequiredService<KernOutboxRelayService>();
        KernNotificationOptions notifOptions = app.Services.GetRequiredService<KernNotificationOptions>();
        INotificationStore store = app.Services.GetRequiredService<INotificationStore>();
        InMemoryMailTransport mailTransport = app.Services.GetRequiredService<InMemoryMailTransport>();
        IRealtimeBackplane backplane = app.Services.GetRequiredService<IRealtimeBackplane>();

        List<RealtimeMessage> realtimeEvents = [];
        await using IAsyncDisposable sub = await backplane.SubscribeAsync(
            (msg, _) =>
            {
                realtimeEvents.Add(msg);
                return ValueTask.CompletedTask;
            },
            ct);

        await using (NpgsqlConnection conn = new(database.ConnectionString))
        {
            await conn.OpenAsync(ct);
            await using NpgsqlTransaction rollbackTx = await conn.BeginTransactionAsync(ct);
            _ = await outbox.NotifyAsync(
                new NotificationRecipient("user-rollback", "rb@example.com", "Rollback User"),
                new TestNotification("task.assigned", "Rolled back", "Should never deliver"),
                notifOptions,
                timeProvider,
                rollbackTx,
                new KernNotificationDispatchOptions { Immediate = false },
                cancellationToken: ct);
            await rollbackTx.RollbackAsync(ct);
        }

        OutboxRelayResult afterRollback = await relay.RelayBatchAsync(ct);
        Assert.Equal(0, afterRollback.Claimed);
        Assert.Equal(0, await store.GetUnreadCountAsync("user-rollback", ct));
        Assert.Empty(mailTransport.SentMessages);
        Assert.Empty(realtimeEvents);

        await using (NpgsqlConnection conn = new(database.ConnectionString))
        {
            await conn.OpenAsync(ct);
            await using NpgsqlTransaction commitTx = await conn.BeginTransactionAsync(ct);
            _ = await outbox.NotifyAsync(
                new NotificationRecipient("user-commit", "ok@example.com", "Commit User"),
                new TestNotification("task.assigned", "Committed", "Should deliver"),
                notifOptions,
                timeProvider,
                commitTx,
                cancellationToken: ct);
            await commitTx.CommitAsync(ct);
        }

        OutboxRelayResult afterCommit = await relay.RelayBatchAsync(ct);
        Assert.Equal(1, afterCommit.Dispatched);
        KernQueueWorker worker = app.Services.GetRequiredService<KernQueueWorker>();
        Assert.Equal(3, await DrainQueueAsync(worker, ct));
        Assert.Equal(1, await store.GetUnreadCountAsync("user-commit", ct));
        Assert.Single(mailTransport.SentMessages);
        Assert.Single(realtimeEvents);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task TelemetryAndLogs_RedactPiiBodiesSubjectsAndEmails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string secretUserId = "secret-user-identifier-xyz";
        const string secretEmail = "private.person@secret-domain.test";
        const string secretTitle = "CONFIDENTIAL_TITLE_TOKEN_987";
        const string secretBody = "CONFIDENTIAL_BODY_PAYLOAD_654";

        List<string> loggedMessages = [];
        ConcurrentQueue<string> tagDump = new();

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static src => string.Equals(src.Name, KernDiagnostics.NotificationsName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
                {
                    tagDump.Enqueue($"{tag.Key}={tag.Value}");
                }
            },
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, KernDiagnostics.NotificationsName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                tagDump.Enqueue($"{tag.Key}={tag.Value}");
            }
        });
        meterListener.Start();

        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        await using WebApplication app = BuildNotificationHost(
            timeProvider,
            postgresUrl: null,
            loggerProvider: new CapturingLoggerProvider(loggedMessages));
        await app.StartAsync(ct);

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            IKernNotifier notifier = scope.ServiceProvider.GetRequiredService<IKernNotifier>();
            _ = await notifier.SendNowAsync(
                new NotificationRecipient(secretUserId, secretEmail, "Secret Person"),
                new TestNotification("task.assigned", secretTitle, secretBody),
                ct);
        }

        string allTags = string.Join(" | ", tagDump);
        string allLogs = string.Join(" | ", loggedMessages);
        string expectedHash = KernNotificationValidation.ComputeRecipientHash(secretUserId);

        Assert.Contains(expectedHash, allTags, StringComparison.Ordinal);
        Assert.DoesNotContain(secretUserId, allTags, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretEmail, allTags, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretTitle, allTags, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretBody, allTags, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain(secretUserId, allLogs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretEmail, allLogs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretTitle, allLogs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretBody, allLogs, StringComparison.OrdinalIgnoreCase);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task RevokedSession_ImmediatelyStopsReceivingRealtimeNotifications()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string userId = "alice-notify-user";

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddKernAuth(static auth =>
        {
            auth.ApplicationName = "Kern.NotifyRevokeTest";
        });
        builder.Services.AddKernRealtime(static rt =>
        {
            rt.AddChannel(
                "users:{userId}",
                static (ctx, _) => ValueTask.FromResult(
                    ctx.User.Identity?.IsAuthenticated == true &&
                    string.Equals(
                        ctx.User.FindFirstValue(ClaimTypes.NameIdentifier),
                        ctx.Parameters["userId"],
                        StringComparison.Ordinal)));
        });
        builder.Services.AddKernNotifications(static notifications =>
        {
            notifications.DefaultChannels = [KernNotificationDefaults.DatabaseChannel, KernNotificationDefaults.RealtimeChannel];
            notifications.UseJobsQueue = false;
        });

        await using WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapKernRealtime();
        app.MapPost("/test/signin", async (HttpContext httpContext, IKernSessionManager sessions) =>
        {
            ClaimsIdentity identity = new(
                [new Claim(ClaimTypes.NameIdentifier, userId)],
                KernAuthDefaults.AuthenticationScheme);
            Guid sessionId = await sessions.SignInAsync(
                httpContext,
                new ClaimsPrincipal(identity),
                cancellationToken: httpContext.RequestAborted);
            return Results.Ok(new { sessionId });
        });
        await app.StartAsync(ct);

        HttpClient client = app.GetTestServer().CreateClient();
        using HttpResponseMessage signIn = await client.PostAsync(new Uri("/test/signin", UriKind.Relative), content: null, ct);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await signIn.Content.ReadAsStringAsync(ct));
        Guid sessionId = doc.RootElement.GetProperty("sessionId").GetGuid();
        string cookieHeader = signIn.Headers.GetValues("Set-Cookie").First().Split(';', 2)[0];

        Channel<RealtimeClientEvent> received = Channel.CreateUnbounded<RealtimeClientEvent>();
        TaskCompletionSource closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using HubConnection connection = new HubConnectionBuilder()
            .WithUrl(
                new Uri("http://localhost/_kern/realtime"),
                options =>
                {
                    options.Transports = HttpTransportType.LongPolling;
                    options.HttpMessageHandlerFactory = _ => app.GetTestServer().CreateHandler();
                    options.Headers.Add("Cookie", cookieHeader);
                })
            .Build();

        connection.On<RealtimeClientEvent>(KernRealtimeHub.ClientEventMethod, evt => received.Writer.TryWrite(evt));
        connection.Closed += _ =>
        {
            closedTcs.TrySetResult();
            return Task.CompletedTask;
        };

        await connection.StartAsync(ct);
        await connection.InvokeAsync("Subscribe", $"users:{userId}", ct);

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            IKernNotifier notifier = scope.ServiceProvider.GetRequiredService<IKernNotifier>();
            _ = await notifier.SendNowAsync(
                new NotificationRecipient(userId),
                new TestNotification("task.assigned", "Before Revoke", "Visible live", [KernNotificationDefaults.RealtimeChannel]),
                ct);
        }

        RealtimeClientEvent firstEvent = await received.Reader.ReadAsync(ct).AsTask().WaitAsync(_timeout, ct);
        Assert.Equal("notification", firstEvent.Event);

        IKernSessionManager sessionManager = app.Services.GetRequiredService<IKernSessionManager>();
        Assert.True(await sessionManager.RevokeSessionAsync(sessionId, ct));
        await closedTcs.Task.WaitAsync(_timeout, ct);

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            IKernNotifier notifier = scope.ServiceProvider.GetRequiredService<IKernNotifier>();
            _ = await notifier.SendNowAsync(
                new NotificationRecipient(userId),
                new TestNotification("task.assigned", "After Revoke", "Must not reach revoked socket", [KernNotificationDefaults.RealtimeChannel]),
                ct);
        }

        await Task.Delay(150, ct);
        Assert.False(received.Reader.TryRead(out _), "Revoked session must not receive realtime notifications.");

        // Revoked cookie must also fail to resubscribe on a fresh connection.
        await using HubConnection reconnect = new HubConnectionBuilder()
            .WithUrl(
                new Uri("http://localhost/_kern/realtime"),
                options =>
                {
                    options.Transports = HttpTransportType.LongPolling;
                    options.HttpMessageHandlerFactory = _ => app.GetTestServer().CreateHandler();
                    options.Headers.Add("Cookie", cookieHeader);
                })
            .Build();
        await reconnect.StartAsync(ct);
        await Assert.ThrowsAsync<HubException>(() => reconnect.InvokeAsync("Subscribe", $"users:{userId}", ct));

        await app.StopAsync(ct);
    }

    private static async Task<int> DrainQueueAsync(KernQueueWorker worker, CancellationToken ct)
    {
        int total = 0;
        while (true)
        {
            int processed = await worker.ProcessOnceAsync("default", ct);
            if (processed == 0)
            {
                return total;
            }

            total += processed;
        }
    }

    private static WebApplication BuildNotificationHost(
        FakeTimeProvider timeProvider,
        string? postgresUrl,
        ILoggerProvider? loggerProvider = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        if (loggerProvider is not null)
        {
            builder.Logging.AddProvider(loggerProvider);
        }

        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        builder.Services.AddKernJobs(jobs =>
        {
            if (postgresUrl is not null)
            {
                jobs.PostgresConnectionString = postgresUrl;
                jobs.UseClientClock = true;
            }
        });
        builder.Services.AddKernOutbox(outbox =>
        {
            if (postgresUrl is not null)
            {
                outbox.PostgresConnectionString = postgresUrl;
                outbox.UseClientClock = true;
            }

            outbox.EnableBackgroundRelay = false;
        });
        builder.Services.AddKernMail(static mail =>
        {
            mail.DefaultFrom = new KernMailAddress("noreply@kern.test", "Kern Test");
        });
        builder.Services.AddKernRealtime(static rt =>
        {
            rt.AddChannel("users:{userId}", static (_, _) => ValueTask.FromResult(true));
        });
        builder.Services.AddKernNotifications(notifications =>
        {
            if (postgresUrl is not null)
            {
                notifications.PostgresConnectionString = postgresUrl;
                notifications.UseClientClock = true;
            }

            notifications.DefaultChannels =
            [
                KernNotificationDefaults.DatabaseChannel,
                KernNotificationDefaults.MailChannel,
                KernNotificationDefaults.RealtimeChannel,
            ];
        });

        WebApplication app = builder.Build();
        return app;
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed record TestNotification(
        string Type,
        string Title,
        string Body,
        IReadOnlyList<string>? Channels = null) : INotification;

    private sealed class CapturingLoggerProvider(List<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(sink);

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(List<string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (sink)
            {
                sink.Add(formatter(state, exception));
            }
        }
    }
}
