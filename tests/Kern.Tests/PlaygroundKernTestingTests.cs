using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Kern.Data;
using Kern.Data.Outbox;
using Kern.Mail;
using Kern.Playground.Components.Mail;
using Kern.Playground.Data;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Kern.Tests;

public sealed class PlaygroundKernTestingTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    [Fact]
    public async Task ActingAsAsync_AuthenticatesRolesAndClaimsForPlaygroundEndpoints()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);

        using HttpClient anonClient = app.CreateClient();
        using HttpResponseMessage anonResponse = await anonClient.GetAsync(new Uri("/api/auth/me", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonResponse.StatusCode);

        using HttpClient memberClient = await app.ActingAsAsync(
            userId: "user-member",
            displayName: "Member User",
            roles: ["Member"],
            claims: [new Claim(ClaimTypes.Email, "member@example.test")],
            cancellationToken: ct);

        using HttpResponseMessage memberMe = await memberClient.GetAsync(new Uri("/api/auth/me", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, memberMe.StatusCode);
        string memberJson = await memberMe.Content.ReadAsStringAsync(ct);
        Assert.Contains("user-member", memberJson, StringComparison.Ordinal);
        Assert.Contains("member@example.test", memberJson, StringComparison.Ordinal);

        using HttpResponseMessage memberAdmin = await memberClient.GetAsync(new Uri("/api/admin/audit", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Forbidden, memberAdmin.StatusCode);

        using HttpClient adminClient = await app.ActingAsAsync(
            userId: "user-admin",
            displayName: "Admin User",
            roles: ["Admin"],
            claims: [new Claim(ClaimTypes.Email, "admin@example.test")],
            cancellationToken: ct);

        using HttpResponseMessage adminAudit = await adminClient.GetAsync(new Uri("/api/admin/audit", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, adminAudit.StatusCode);

        using HttpResponseMessage accountResponse = await adminClient.GetInertiaAsync("/account", ct);
        using InertiaTestResponse accountPage = await accountResponse.AssertInertiaAsync("Account", ct);
        Assert.True(accountPage.HasProp("auth.user"));
        Assert.Equal("Admin User", accountPage.GetProp<string>("auth.user.name"));
    }

    [Fact]
    public async Task CreatingTask_RecordsQueuedJobTemplateMailRealtimeAndRunsPendingJobs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset fixedTime = new(2026, 6, 15, 10, 30, 0, TimeSpan.Zero);

        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(
            options => options.StartTimeUtc = fixedTime,
            ct);
        using HttpClient client = app.CreateClient();

        app.Mail.AssertNothingSent();
        app.Jobs.AssertNothingQueued();
        app.Realtime.AssertNothingBroadcast();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Ship testing helpers", notes = "Cover every subsystem" },
            ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        TaskItem? created = await response.Content.ReadFromJsonAsync<TaskItem>(ct);
        Assert.NotNull(created);
        Assert.Equal(fixedTime, created.CreatedAt);

        AuditTaskCreatedJob queuedJob = app.Jobs.AssertQueued<AuditTaskCreatedJob>(
            job => job.TaskId == created.Id && job.Title == "Ship testing helpers");
        Assert.Equal(created.Id, queuedJob.TaskId);

        SentMailRecord mailRecord = app.Mail.AssertSent<TaskCreatedEmail>(record =>
            record.Message.Subject.Contains("Ship testing helpers", StringComparison.Ordinal));
        Assert.True(mailRecord.Queued);
        Assert.NotNull(mailRecord.Message.HtmlBody);
        app.Mail.AssertSentTo("tasks@kern.playground.local");
        Assert.Empty(app.Mail.DeliveredMessages);

        app.Realtime.AssertInvalidated("tasks");
        app.Realtime.AssertBroadcast("tasks", "invalidate");

        int processed = await app.Jobs.RunPendingAsync(ct);
        Assert.Equal(2, processed);

        // Delivering the queued SendMailJob must not duplicate the recorded SentMailRecord.
        Assert.Single(app.Mail.Messages);
        Assert.Single(app.Mail.DeliveredMessages);

        ITaskAuditLog auditLog = app.Services.GetRequiredService<ITaskAuditLog>();
        Assert.Contains(
            auditLog.GetEntries(),
            entry => entry.TaskId == created.Id
                && entry.Title == "Ship testing helpers"
                && entry.RecordedAt == fixedTime);
    }

    [Fact]
    public async Task DirectTemplateMail_RecordsOnceWithoutDuplicatingTransportDelivery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        IKernMailer mailer = scope.ServiceProvider.GetRequiredService<IKernMailer>();

        _ = await mailer.SendTemplateNowAsync<TaskCreatedEmail>(
            new KernMailTemplateMessage
            {
                To = [new KernMailAddress("direct@example.test", "Direct User")],
                Subject = "Direct test message",
            },
            new Dictionary<string, object?>
            {
                ["TaskId"] = 42,
                ["TaskTitle"] = "Direct task",
                ["Notes"] = "Sent immediately",
            },
            ct);

        SentMailRecord sent = app.Mail.AssertSent<TaskCreatedEmail>(static r => r.Message.Subject == "Direct test message");
        Assert.False(sent.Queued);
        Assert.Single(app.Mail.Messages);
        Assert.Single(app.Mail.DeliveredMessages);
        app.Mail.AssertSentTo("direct@example.test");

        app.Mail.Clear();
        app.Mail.AssertNothingSent();
        Assert.Empty(app.Mail.DeliveredMessages);
    }

    [Fact]
    public async Task StorageAssertions_VerifyUploadReadAndDeleteAgainstInMemoryFake()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);
        using HttpClient client = app.CreateClient();

        const string key = "notes/hello.txt";
        await app.Storage.AssertMissingAsync(key, ct);

        using StringContent uploadContent = new("hello kern testing", Encoding.UTF8);
        uploadContent.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        using HttpResponseMessage uploadResponse = await client.PostAsync(
            new Uri($"/api/storage/files?key={Uri.EscapeDataString(key)}", UriKind.Relative),
            uploadContent,
            ct);
        Assert.Equal(HttpStatusCode.Created, uploadResponse.StatusCode);

        await app.Storage.AssertExistsAsync(key, ct);
        string storedText = await app.Storage.ReadStringAsync(key, ct);
        Assert.Equal("hello kern testing", storedText);

        using HttpResponseMessage deleteResponse = await client.DeleteAsync(
            new Uri($"/api/storage/files/{key}", UriKind.Relative),
            ct);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        await app.Storage.AssertMissingAsync(key, ct);
    }

    [Fact]
    public async Task InertiaAssertions_ValidateHtmlJsonSharedPropsAndPartialReloads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);
        using HttpClient client = app.CreateClient();

        using HttpResponseMessage htmlResponse = await client.GetAsync(new Uri("/tasks", UriKind.Relative), ct);
        using InertiaTestResponse htmlPage = await htmlResponse.AssertInertiaAsync("Tasks", ct);
        Assert.Equal("/tasks", htmlPage.Url);
        Assert.NotNull(htmlPage.Version);
        Assert.True(htmlPage.HasProp("tasks"));
        Assert.True(htmlPage.HasProp("appName"));
        Assert.False(htmlPage.HasProp("tips"));
        Assert.Equal("Kern Playground", htmlPage.GetProp<string>("appName"));

        using HttpResponseMessage jsonResponse = await client.GetInertiaAsync("/tasks", ct);
        using InertiaTestResponse jsonPage = await jsonResponse.AssertInertiaAsync("Tasks", ct);
        Assert.True(jsonPage.HasProp("tasks"));
        Assert.False(jsonPage.HasProp("tips"));

        using HttpResponseMessage partialResponse = await client.GetInertiaPartialAsync("/tasks", "Tasks", ["tips"], ct);
        using InertiaTestResponse partialPage = await partialResponse.AssertInertiaAsync("Tasks", ct);
        Assert.True(partialPage.HasProp("tips"));
        string[] tips = partialPage.GetProp<string[]>("tips");
        Assert.NotEmpty(tips);
    }

    [Fact]
    public async Task UsePostgres_ProvisionsIsolatedDatabasePersistsTasksAndDropsOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string adminConnectionString = ResolvePostgresConnectionString();
        string databaseName;
        DateTimeOffset initialTime = new(2026, 7, 1, 8, 0, 0, TimeSpan.Zero);

        await using (KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(
            options =>
            {
                options.StartTimeUtc = initialTime;
                options.UsePostgres(
                    adminConnectionString,
                    configureServices: static (services, connectionString) =>
                    {
                        services.RemoveAll<ITaskRepository>();
                        services.RemoveAll<ITaskOutboxWriter>();
                        services.RemoveAll<IOutboxStore>();
                        services.RemoveAll<InMemoryOutboxStore>();
                        services.AddKernPostgres<PlaygroundDbContext>(postgres => postgres.ConnectionString = connectionString);
                        services.AddScoped<ITaskRepository, PostgresTaskRepository>();
                        services.AddScoped<ITaskOutboxWriter, PostgresTaskOutboxWriter>();
                        services.AddSingleton<IOutboxStore>(sp =>
                        {
                            KernOutboxOptions outboxOptions = sp.GetRequiredService<KernOutboxOptions>();
                            return new PostgresOutboxStore(
                                connectionString,
                                sp.GetRequiredService<TimeProvider>(),
                                outboxOptions.UseClientClock,
                                outboxOptions);
                        });
                    });
            },
            ct))
        {
            Assert.NotNull(app.PostgresDatabase);
            Assert.NotNull(app.PostgresConnectionString);
            databaseName = app.PostgresDatabase.DatabaseName;

            await using (AsyncServiceScope migrateScope = app.Services.CreateAsyncScope())
            {
                PlaygroundDbContext db = migrateScope.ServiceProvider.GetRequiredService<PlaygroundDbContext>();
                await db.Database.MigrateAsync(ct);
            }

            app.Time.Advance(TimeSpan.FromHours(2));
            using HttpClient client = app.CreateClient();

            using HttpResponseMessage postResponse = await client.PostAsJsonAsync(
                new Uri("/api/tasks", UriKind.Relative),
                new { title = "Postgres task", notes = "Isolated DB test" },
                ct);
            Assert.Equal(HttpStatusCode.Created, postResponse.StatusCode);

            using HttpResponseMessage getResponse = await client.GetAsync(new Uri("/api/tasks", UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
            TaskItem[]? tasks = await getResponse.Content.ReadFromJsonAsync<TaskItem[]>(ct);
            Assert.NotNull(tasks);
            Assert.Single(tasks);
            Assert.Equal("Postgres task", tasks[0].Title);
            Assert.Equal(initialTime.AddHours(2), tasks[0].CreatedAt);
        }

        await using NpgsqlConnection adminConnection = new(adminConnectionString);
        await adminConnection.OpenAsync(ct);
        await using NpgsqlCommand checkCommand = new(
            "SELECT COUNT(*) FROM pg_database WHERE datname = @name;",
            adminConnection);
        checkCommand.Parameters.AddWithValue("name", databaseName);
        long remaining = (long)(await checkCommand.ExecuteScalarAsync(ct) ?? 0L);
        Assert.Equal(0L, remaining);
    }

    private static string ResolvePostgresConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
}
