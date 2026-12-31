using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Kern.Mail;
using Kern.Playground.Components.Mail;
using Kern.Playground.Jobs;
using Kern.Realtime;
using Kern.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class KernTestingTests
{
    private const string _secretToken = "TOP_SECRET_TOKEN_SHOULD_NOT_LEAK_9f8e7d";

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ActingAsAsync_RejectsBlankUserId(string userId)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            app.ActingAsAsync(userId, cancellationToken: ct));
    }

    [Fact]
    public async Task ActingAsAsync_RejectsBlankRoleAndNullClaim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            app.ActingAsAsync("user-1", roles: ["  "], cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            app.ActingAsAsync("user-1", claims: [null!], cancellationToken: ct));
    }

    [Fact]
    public async Task AssertionHelpers_RejectBadInputs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);
        using HttpClient client = app.CreateClient();

        Assert.Throws<ArgumentException>(() => app.Mail.AssertSentTo("   "));
        Assert.Throws<ArgumentException>(() => app.Realtime.AssertBroadcast("   "));
        Assert.Throws<ArgumentException>(() => app.Realtime.AssertBroadcast("tasks", "   "));
        await Assert.ThrowsAsync<ArgumentException>(() => app.Storage.AssertExistsAsync("   ", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => app.Storage.AssertMissingAsync("", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => app.Storage.ReadStringAsync(" ", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetInertiaAsync("   ", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetInertiaPartialAsync("/tasks", " ", ["tips"], ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetInertiaPartialAsync("/tasks", "Tasks", [], ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetInertiaPartialAsync("/tasks", "Tasks", ["  "], ct));

        using HttpResponseMessage response = await client.GetInertiaAsync("/tasks", ct);
        using InertiaTestResponse page = await response.AssertInertiaAsync("Tasks", ct);
        Assert.Throws<ArgumentException>(() => page.HasProp("  "));
        Assert.Throws<ArgumentException>(() => page.GetProp<string>("  "));
    }

    [Fact]
    public async Task FailingAssertions_ThrowKernAssertionExceptionWithoutLeakingSecrets()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);
        using HttpClient client = app.CreateClient();

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            IKernMailer mailer = scope.ServiceProvider.GetRequiredService<IKernMailer>();
            _ = await mailer.SendNowAsync(
                new KernMailMessage
                {
                    To = [new KernMailAddress("secret@example.test")],
                    Subject = $"Reset {_secretToken}",
                    TextBody = $"Link contains {_secretToken}",
                },
                ct);

            IKernBroadcaster broadcaster = scope.ServiceProvider.GetRequiredService<IKernBroadcaster>();
            await broadcaster.BroadcastAsync("tasks", "updated", new { token = _secretToken }, ct);
        }

        KernAssertionException mailEx = Assert.Throws<KernAssertionException>(() =>
            app.Mail.AssertSent<TaskCreatedEmail>());
        Assert.DoesNotContain(_secretToken, mailEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret@example.test", mailEx.Message, StringComparison.Ordinal);

        KernAssertionException mailToEx = Assert.Throws<KernAssertionException>(() =>
            app.Mail.AssertSentTo("missing@example.test"));
        Assert.DoesNotContain(_secretToken, mailToEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("missing@example.test", mailToEx.Message, StringComparison.Ordinal);

        KernAssertionException nothingSentEx = Assert.Throws<KernAssertionException>(() =>
            app.Mail.AssertNothingSent());
        Assert.DoesNotContain(_secretToken, nothingSentEx.Message, StringComparison.Ordinal);

        KernAssertionException jobEx = Assert.Throws<KernAssertionException>(() =>
            app.Jobs.AssertQueued<AuditTaskCreatedJob>());
        Assert.Contains("AuditTaskCreatedJob", jobEx.Message, StringComparison.Ordinal);

        KernAssertionException realtimeEx = Assert.Throws<KernAssertionException>(() =>
            app.Realtime.AssertBroadcast("tasks", "missing-event"));
        Assert.DoesNotContain(_secretToken, realtimeEx.Message, StringComparison.Ordinal);

        KernAssertionException nothingBroadcastEx = Assert.Throws<KernAssertionException>(() =>
            app.Realtime.AssertNothingBroadcast());
        Assert.DoesNotContain(_secretToken, nothingBroadcastEx.Message, StringComparison.Ordinal);

        KernAssertionException storageMissingEx = await Assert.ThrowsAsync<KernAssertionException>(() =>
            app.Storage.AssertExistsAsync("does-not-exist.txt", ct));
        Assert.Contains("does-not-exist.txt", storageMissingEx.Message, StringComparison.Ordinal);

        KernAssertionException readMissingEx = await Assert.ThrowsAsync<KernAssertionException>(() =>
            app.Storage.ReadStringAsync("does-not-exist.txt", ct));
        Assert.Contains("does-not-exist.txt", readMissingEx.Message, StringComparison.Ordinal);

        using HttpResponseMessage nonInertia = await client.GetAsync(new Uri("/api/ping", UriKind.Relative), ct);
        _ = await Assert.ThrowsAsync<KernAssertionException>(() => nonInertia.AssertInertiaAsync(cancellationToken: ct));

        using HttpResponseMessage inertiaResponse = await client.GetInertiaAsync("/tasks", ct);
        _ = await Assert.ThrowsAsync<KernAssertionException>(() => inertiaResponse.AssertInertiaAsync("WrongComponent", ct));

        using HttpResponseMessage inertiaOk = await client.GetInertiaAsync("/tasks", ct);
        using InertiaTestResponse page = await inertiaOk.AssertInertiaAsync("Tasks", ct);
        _ = Assert.Throws<KernAssertionException>(() => page.GetProp<string>("missingProp"));
        _ = Assert.Throws<KernAssertionException>(() => page.GetProp<int>("appName"));
    }

    [Fact]
    public async Task DoubleDispose_IsSafeAndSubsequentHostAccessThrowsObjectDisposed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);
        _ = app.CreateClient();

        await app.DisposeAsync();
        await app.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => app.CreateClient());
        Assert.Throws<ObjectDisposedException>(() => _ = app.Services);
    }

    [Fact]
    public async Task UsePostgres_WithoutInitialize_ThrowsInvalidOperationException()
    {
        await using KernTestApp<Program> app = new(options =>
            options.UsePostgres("Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern"));

        Assert.Throws<InvalidOperationException>(() => app.CreateClient());
    }

    [Fact]
    public async Task DisabledFakes_ThrowClearInvalidOperationException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(
            options => options.UseFakes = false,
            ct);

        Assert.Throws<InvalidOperationException>(() => _ = app.Mail);
        Assert.Throws<InvalidOperationException>(() => _ = app.Jobs);
        Assert.Throws<InvalidOperationException>(() => _ = app.Storage);
        Assert.Throws<InvalidOperationException>(() => _ = app.Realtime);
    }

    [Fact]
    public async Task ConcurrentApps_KeepFakesAndClockCompletelyIsolated()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset timeA = new(2026, 1, 10, 9, 0, 0, TimeSpan.Zero);
        DateTimeOffset timeB = new(2027, 2, 20, 15, 0, 0, TimeSpan.Zero);

        await using KernTestApp<Program> appA = await KernTestApp<Program>.CreateAsync(
            options => options.StartTimeUtc = timeA,
            ct);
        await using KernTestApp<Program> appB = await KernTestApp<Program>.CreateAsync(
            options => options.StartTimeUtc = timeB,
            ct);

        using HttpClient clientA = appA.CreateClient();
        using HttpClient clientB = appB.CreateClient();

        using HttpResponseMessage responseA = await clientA.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Task in A" },
            ct);
        Assert.Equal(HttpStatusCode.Created, responseA.StatusCode);

        appA.Jobs.AssertQueued<AuditTaskCreatedJob>(static j => j.Title == "Task in A");
        appA.Mail.AssertSent<TaskCreatedEmail>(static r => r.Message.Subject.Contains("Task in A", StringComparison.Ordinal));
        appA.Realtime.AssertInvalidated("tasks");

        appB.Jobs.AssertNothingQueued();
        appB.Mail.AssertNothingSent();
        appB.Realtime.AssertNothingBroadcast();

        Assert.Equal(timeA, appA.Time.GetUtcNow());
        Assert.Equal(timeB, appB.Time.GetUtcNow());

        using HttpResponseMessage listB = await clientB.GetAsync(new Uri("/api/tasks", UriKind.Relative), ct);
        string bodyB = await listB.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("Task in A", bodyB, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PushBulkAsync_RecordsOnlyActuallyEnqueuedItemsWhenDeduplicated()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(cancellationToken: ct);
        Kern.Jobs.IKernQueue queue = app.Services.GetRequiredService<Kern.Jobs.IKernQueue>();

        int enqueued = await queue.DispatchBulkAsync(
            [
                new AuditTaskCreatedJob(1, "First"),
                new AuditTaskCreatedJob(2, "Duplicate"),
            ],
            new Kern.Jobs.KernDispatchOptions { DeduplicationKey = "dedup-key-1" },
            ct);

        Assert.Equal(1, enqueued);
        Assert.Single(app.Jobs.QueuedItems);
        _ = app.Jobs.AssertQueued<AuditTaskCreatedJob>(static j => j.TaskId == 1);
    }
}
