using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Playground.Bootstrap;
using Microsoft.AspNetCore.Mvc.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

[Collection("Observability")]
public sealed class PlaygroundScaleAndObservabilityTests
{
    private const int _authLoginPermitLimit = 20;
    private const int _assistantRunPermitLimit = 10;

    private static readonly Uri _taskStatsUri = new("/api/tasks/stats", UriKind.Relative);
    private static readonly Uri _tasksUri = new("/api/tasks", UriKind.Relative);
    private static readonly Uri _apiLoginUri = new("/api/auth/login", UriKind.Relative);
    private static readonly Uri _assistantRunsUri = new("/api/assistant/runs", UriKind.Relative);
    private static readonly string[] _telemetryInfoArgs = ["telemetry:info"];
    private static readonly string[] _cacheStatsArgs = ["cache:stats"];
    private static readonly string[] _rateLimitListArgs = ["ratelimit:list"];

    [Fact]
    public async Task TaskStatsEndpoint_CachesResultsAndInvalidatesOnTaskCreate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string uniqueTitle = $"Phase 7 Cache Test {Guid.NewGuid():N}";
        ConcurrentQueue<Activity> captured = new();

        using ActivityListener listener = new()
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, KernDiagnostics.CacheName, StringComparison.Ordinal) ||
                string.Equals(source.Name, KernDiagnostics.JobsName, StringComparison.Ordinal) ||
                string.Equals(source.Name, KernDiagnostics.RealtimeName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        int initialTotal;
        int initialCompleted;
        int initialPending;
        using (HttpResponseMessage initialStatsResponse = await client.GetAsync(_taskStatsUri, ct))
        {
            Assert.Equal(HttpStatusCode.OK, initialStatsResponse.StatusCode);
            using JsonDocument initialDoc = await ReadJsonAsync(initialStatsResponse, ct);
            initialTotal = initialDoc.RootElement.GetProperty("total").GetInt32();
            initialCompleted = initialDoc.RootElement.GetProperty("completed").GetInt32();
            initialPending = initialDoc.RootElement.GetProperty("pending").GetInt32();
        }

        using (HttpResponseMessage createResponse = await client.PostAsJsonAsync(
            _tasksUri,
            new { title = uniqueTitle, notes = "Verifies task stats cache invalidation" },
            ct))
        {
            Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        }

        using (HttpResponseMessage updatedStatsResponse = await client.GetAsync(_taskStatsUri, ct))
        {
            Assert.Equal(HttpStatusCode.OK, updatedStatsResponse.StatusCode);
            using JsonDocument updatedDoc = await ReadJsonAsync(updatedStatsResponse, ct);
            Assert.Equal(initialTotal + 1, updatedDoc.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(initialCompleted, updatedDoc.RootElement.GetProperty("completed").GetInt32());
            Assert.Equal(initialPending + 1, updatedDoc.RootElement.GetProperty("pending").GetInt32());
        }

        Activity[] activities = [.. captured];
        Assert.Contains(activities, static a => string.Equals(a.OperationName, "kern.cache.get", StringComparison.Ordinal));
        Assert.Contains(activities, static a => string.Equals(a.OperationName, "kern.cache.set", StringComparison.Ordinal));
        Assert.Contains(activities, static a => string.Equals(a.OperationName, "kern.cache.remove", StringComparison.Ordinal));
        Assert.Contains(
            activities,
            static a =>
                string.Equals(a.OperationName, "kern.realtime.broadcast", StringComparison.Ordinal) &&
                string.Equals(GetTagString(a, "kern.realtime.channel_prefix"), "tasks", StringComparison.Ordinal));

        foreach (Activity activity in activities)
        {
            AssertTagsExclude(activity, uniqueTitle, "tasks:stats", "tasks-stats");

            if (string.Equals(activity.Source.Name, KernDiagnostics.CacheName, StringComparison.Ordinal))
            {
                foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
                {
                    Assert.True(
                        string.Equals(tag.Key, "kern.cache.operation", StringComparison.Ordinal) ||
                        string.Equals(tag.Key, "kern.cache.outcome", StringComparison.Ordinal),
                        $"Unexpected cache telemetry tag '{tag.Key}'.");
                }
            }
        }
    }

    [Fact]
    public async Task ApiLogin_EnforcesAuthLoginRateLimit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        for (int i = 0; i < _authLoginPermitLimit; i++)
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync(
                _apiLoginUri,
                new { email = "nobody@example.com", password = "wrong" },
                ct);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using HttpResponseMessage rejected = await client.PostAsJsonAsync(
            _apiLoginUri,
            new { email = "nobody@example.com", password = "wrong" },
            ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);

        AssertRetryAfterHeader(rejected);
        string body = await rejected.Content.ReadAsStringAsync(ct);
        using JsonDocument doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.TryGetProperty("retryAfterSeconds", out JsonElement retryProp));
        Assert.True(retryProp.GetInt32() >= 1);
        Assert.DoesNotContain("ip:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unknown", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AssistantRuns_EnforcesRateLimit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        for (int i = 0; i < _assistantRunPermitLimit; i++)
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync(
                _assistantRunsUri,
                new { prompt = "List tasks" },
                ct);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        using HttpResponseMessage rejected = await client.PostAsJsonAsync(
            _assistantRunsUri,
            new { prompt = "List tasks" },
            ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);

        AssertRetryAfterHeader(rejected);
        string body = await rejected.Content.ReadAsStringAsync(ct);
        using JsonDocument doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.TryGetProperty("retryAfterSeconds", out JsonElement retryProp));
        Assert.True(retryProp.GetInt32() >= 1);
        Assert.DoesNotContain("ip:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unknown", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlaygroundCliCommands_ExposeObservabilityCacheAndRateLimiting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string expectedDriver = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DATABASE_URL"))
            ? "memory"
            : "postgres";

        string telemetryOutput = await RunPlaygroundCommandAsync(_telemetryInfoArgs, ct);
        Assert.Contains("Service Name", telemetryOutput, StringComparison.Ordinal);
        Assert.Contains("kern-playground", telemetryOutput, StringComparison.Ordinal);
        Assert.Contains(KernDiagnostics.CacheName, telemetryOutput, StringComparison.Ordinal);
        Assert.Contains(KernDiagnostics.RateLimitingName, telemetryOutput, StringComparison.Ordinal);

        string cacheOutput = await RunPlaygroundCommandAsync(_cacheStatsArgs, ct);
        Assert.Contains("Driver", cacheOutput, StringComparison.Ordinal);
        Assert.Contains(expectedDriver, cacheOutput, StringComparison.Ordinal);
        Assert.Contains("Active Entries", cacheOutput, StringComparison.Ordinal);

        string rateLimitOutput = await RunPlaygroundCommandAsync(_rateLimitListArgs, ct);
        Assert.Contains("rate limit buckets", rateLimitOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedDriver, rateLimitOutput, StringComparison.Ordinal);
    }

    private static async Task<string> RunPlaygroundCommandAsync(string[] args, CancellationToken ct)
    {
        using TestConsole console = new();
        console.Width(200);

        KernOptions options = AppOptions.Create();
        options.Console = console;
        options.EnableStaticAssets = false;

        int exitCode = await KernApp.RunAsync(args, options, ct);
        Assert.Equal(0, exitCode);
        return console.Output;
    }

    private static void AssertRetryAfterHeader(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values));
        string raw = Assert.Single(values);
        Assert.True(int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds));
        Assert.True(seconds >= 1);
    }

    private static string? GetTagString(Activity activity, string key)
    {
        foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
        {
            if (string.Equals(tag.Key, key, StringComparison.Ordinal))
            {
                return Convert.ToString(tag.Value, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static void AssertTagsExclude(Activity activity, params string[] forbidden)
    {
        foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
        {
            string value = Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? string.Empty;
            foreach (string secret in forbidden)
            {
                Assert.DoesNotContain(secret, tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(secret, value, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
}
