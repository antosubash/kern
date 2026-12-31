using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core.Notifications;
using Kern.Data.Notifications;
using Kern.Jobs.Worker;
using Kern.Playground.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kern.Tests;

public sealed class NotificationPlaygroundAndBellTests
{
    [Fact]
    public async Task NotificationBell_RendersAccessibleZeroJsHtml()
    {
        ServiceCollection services = new();
        services.AddLogging();
        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());

        string zeroHtml = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<KernNotificationBell>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["UnreadCount"] = 0L,
                }));
            return root.ToHtmlString();
        });
        Assert.Contains("aria-label=\"Notifications, no unread notifications\"", zeroHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("kern-notification-bell-badge", zeroHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", zeroHtml, StringComparison.OrdinalIgnoreCase);

        string manyHtml = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<KernNotificationBell>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["UnreadCount"] = 150L,
                    ["Active"] = true,
                }));
            return root.ToHtmlString();
        });
        Assert.Contains("aria-label=\"Notifications, 150 unread\"", manyHtml, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", manyHtml, StringComparison.Ordinal);
        Assert.True(
            manyHtml.Contains(">99+<", StringComparison.Ordinal) || manyHtml.Contains(">99&#x2B;<", StringComparison.Ordinal),
            $"Unexpected badge HTML: {manyHtml}");
    }

    [Fact]
    public async Task PlaygroundAssignTaskAndNotificationsApi_WorkEndToEnd()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
        });

        using HttpResponseMessage unauthApi = await client.GetAsync(new Uri("/api/notifications", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthApi.StatusCode);

        string password = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD") ?? "kern-demo-pass";
        using HttpResponseMessage login = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email = "demo@kern.dev", password },
            ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using HttpResponseMessage createTask = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Notify me task", notes = "assign test" },
            ct);
        Assert.Equal(HttpStatusCode.Created, createTask.StatusCode);
        TaskItem? task = await createTask.Content.ReadFromJsonAsync<TaskItem>(ct);
        Assert.NotNull(task);

        using HttpResponseMessage assign = await client.PostAsJsonAsync(
            new Uri($"/api/tasks/{task.Id}/assign", UriKind.Relative),
            new { assigneeUserId = "demo-user" },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, assign.StatusCode);

        KernQueueWorker worker = factory.Services.GetRequiredService<KernQueueWorker>();
        while (await worker.ProcessOnceAsync("default", ct) > 0)
        {
        }

        using HttpResponseMessage unreadResp = await client.GetAsync(new Uri("/api/notifications/unread-count", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, unreadResp.StatusCode);
        using JsonDocument unreadDoc = JsonDocument.Parse(await unreadResp.Content.ReadAsStringAsync(ct));
        Assert.Equal(1, unreadDoc.RootElement.GetProperty("unreadCount").GetInt64());

        // Unknown channel on preferences API fails with HTTP 400.
        using HttpResponseMessage badPref = await client.PutAsJsonAsync(
            new Uri("/api/notifications/preferences", UriKind.Relative),
            new { channel = "sms", enabled = false },
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, badPref.StatusCode);

        // Unknown query parameter on notifications API fails with HTTP 400.
        using HttpResponseMessage badQuery = await client.GetAsync(
            new Uri("/api/notifications?bogus=1", UriKind.Relative),
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, badQuery.StatusCode);
    }

    [Fact]
    public void Validator_AggregatesErrorsWithoutLeakingConnectionString()
    {
        KernNotificationsDataOptions options = new()
        {
            PostgresConnectionString = "not=valid;Password=super-secret-value",
            DefaultChannels = [],
            QueueName = "bad queue!",
            MaxAttempts = 0,
            DefaultPageSize = 50,
            MaxPageSize = 10,
        };

        IReadOnlyList<string> errors = KernNotificationsValidator.CollectErrors(options);
        Assert.True(errors.Count >= 4);
        Assert.DoesNotContain(errors, static e => e.Contains("super-secret-value", StringComparison.Ordinal));
    }
}
