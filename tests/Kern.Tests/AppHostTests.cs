using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using System.Xml.Linq;
using Kern.AppHost;
using Kern.Auth;
using Kern.Cache;
using Kern.Core;
using Kern.Core.Idempotency;
using Kern.Core.Locks;
using Kern.Data.Testing;
using Kern.Playground.Bootstrap;
using Kern.Playground.Data;
using Kern.Playground.Services;
using Kern.RateLimiting;
using Kern.Realtime;
using Kern.Realtime.Hubs;
using Kern.Redis.Drivers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StackExchange.Redis;

namespace Kern.Tests;

public sealed class AppHostTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _defaultRedisConnectionString = "127.0.0.1:6379";

    private static readonly TimeSpan _eventTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _workerTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public void SourcePackages_DoNotReferenceAspire()
    {
        string repoRoot = FindRepoRoot();
        string srcDir = Path.Combine(repoRoot, "src");
        string[] projectFiles = Directory.GetFiles(srcDir, "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(projectFiles);

        foreach (string projectFile in projectFiles)
        {
            XDocument doc = XDocument.Load(projectFile);
            string? sdkAttr = doc.Root?.Attribute("Sdk")?.Value;
            Assert.False(
                sdkAttr is not null && sdkAttr.Contains("Aspire", StringComparison.OrdinalIgnoreCase),
                $"Project '{projectFile}' must not use an Aspire SDK.");

            foreach (XElement sdkElement in doc.Descendants().Where(static e => e.Name.LocalName == "Sdk"))
            {
                string? name = sdkElement.Attribute("Name")?.Value;
                Assert.False(
                    name is not null && name.Contains("Aspire", StringComparison.OrdinalIgnoreCase),
                    $"Project '{projectFile}' must not reference Aspire SDK '{name}'.");
            }

            foreach (XElement packageRef in doc.Descendants().Where(static e => e.Name.LocalName == "PackageReference"))
            {
                string? include = packageRef.Attribute("Include")?.Value;
                Assert.False(
                    include is not null && include.Contains("Aspire", StringComparison.OrdinalIgnoreCase),
                    $"Packable source project '{projectFile}' must not reference Aspire package '{include}'.");
            }
        }
    }

    [Fact]
    public void KernAppHostOptions_DefaultsAndValidOverrides()
    {
        KernAppHostOptions defaults = KernAppHostOptions.Parse(new Dictionary<string, string?>(StringComparer.Ordinal));
        Assert.Equal(KernAppHostOptions.DefaultBucketName, defaults.BucketName);
        Assert.Equal(KernAppHostOptions.DefaultWebNodeCount, defaults.WebNodeCount);
        Assert.Equal(KernAppHostOptions.DefaultMinioApiPort, defaults.MinioApiPort);
        Assert.Equal(KernAppHostOptions.DefaultMinioConsolePort, defaults.MinioConsolePort);

        KernAppHostOptions custom = KernAppHostOptions.Parse(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [KernAppHostOptions.BucketEnvKey] = "my-local.bucket-1",
            [KernAppHostOptions.WebNodesEnvKey] = "3",
            [KernAppHostOptions.MinioApiPortEnvKey] = "19000",
            [KernAppHostOptions.MinioConsolePortEnvKey] = "19001",
        });

        Assert.Equal("my-local.bucket-1", custom.BucketName);
        Assert.Equal(3, custom.WebNodeCount);
        Assert.Equal(19000, custom.MinioApiPort);
        Assert.Equal(19001, custom.MinioConsolePort);
        Assert.Equal("web-a", KernAppHostOptions.GetWebNodeName(0));
        Assert.Equal("web-b", KernAppHostOptions.GetWebNodeName(1));
        Assert.Equal("web-c", KernAppHostOptions.GetWebNodeName(2));
        Assert.Throws<ArgumentOutOfRangeException>(static () => KernAppHostOptions.GetWebNodeName(-1));
        Assert.Throws<ArgumentOutOfRangeException>(static () => KernAppHostOptions.GetWebNodeName(10));
    }

    [Theory]
    [InlineData(KernAppHostOptions.BucketEnvKey, "")]
    [InlineData(KernAppHostOptions.BucketEnvKey, "   ")]
    [InlineData(KernAppHostOptions.BucketEnvKey, "ab")]
    [InlineData(KernAppHostOptions.BucketEnvKey, "UPPERCASE-BUCKET")]
    [InlineData(KernAppHostOptions.BucketEnvKey, "bad..bucket")]
    [InlineData(KernAppHostOptions.BucketEnvKey, "-leading-hyphen")]
    [InlineData(KernAppHostOptions.BucketEnvKey, "trailing-hyphen-")]
    [InlineData(KernAppHostOptions.BucketEnvKey, "127.0.0.1")]
    [InlineData(KernAppHostOptions.BucketEnvKey, " padded-bucket ")]
    [InlineData(KernAppHostOptions.WebNodesEnvKey, "")]
    [InlineData(KernAppHostOptions.WebNodesEnvKey, "two")]
    [InlineData(KernAppHostOptions.WebNodesEnvKey, "2.5")]
    [InlineData(KernAppHostOptions.WebNodesEnvKey, "-1")]
    [InlineData(KernAppHostOptions.WebNodesEnvKey, "0")]
    [InlineData(KernAppHostOptions.WebNodesEnvKey, "11")]
    [InlineData(KernAppHostOptions.MinioApiPortEnvKey, "")]
    [InlineData(KernAppHostOptions.MinioApiPortEnvKey, "abc")]
    [InlineData(KernAppHostOptions.MinioApiPortEnvKey, "1023")]
    [InlineData(KernAppHostOptions.MinioApiPortEnvKey, "65536")]
    [InlineData(KernAppHostOptions.MinioConsolePortEnvKey, "9000")]
    [InlineData("KERN_APPHOST_UNKNOWN", "value")]
    public void KernAppHostOptions_RejectsBadInputs(string key, string value)
    {
        Dictionary<string, string?> settings = new(StringComparer.Ordinal)
        {
            [key] = value,
        };

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => KernAppHostOptions.Parse(settings));
        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KernAppHostOptions_RejectsTooLongValuesAndAggregatesErrors()
    {
        string tooLong = new('a', KernAppHostOptions.MaxSettingValueLength + 1);
        Dictionary<string, string?> settings = new(StringComparer.Ordinal)
        {
            [KernAppHostOptions.BucketEnvKey] = tooLong,
            [KernAppHostOptions.WebNodesEnvKey] = "not-a-number",
            ["KERN_APPHOST_BOGUS"] = "1",
        };

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => KernAppHostOptions.Parse(settings));
        Assert.Contains(KernAppHostOptions.BucketEnvKey, ex.Message, StringComparison.Ordinal);
        Assert.Contains(KernAppHostOptions.WebNodesEnvKey, ex.Message, StringComparison.Ordinal);
        Assert.Contains("KERN_APPHOST_BOGUS", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KernAppHostOptions_GenerateEphemeralSecret_IsUniqueHexAndRedacted()
    {
        string first = KernAppHostOptions.GenerateEphemeralSecret();
        string second = KernAppHostOptions.GenerateEphemeralSecret();

        Assert.Equal(64, first.Length);
        Assert.Equal(64, second.Length);
        Assert.NotEqual(first, second);
        Assert.All(first, static ch => Assert.True(char.IsAsciiHexDigitLower(ch)));

        KernAppHostOptions options = KernAppHostOptions.Parse(new Dictionary<string, string?>(StringComparer.Ordinal));
        string text = options.ToString();
        Assert.DoesNotContain(first, text, StringComparison.Ordinal);
        Assert.DoesNotContain(second, text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlaygroundAppOptions_WithoutRedisUrl_KeepsDefaultNonRedisDrivers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create(databaseConnectionString: null, redisConnectionString: null, redisKeyPrefix: null);
        options.EnableStaticAssets = false;
        await using WebApplication app = KernApp.Build(["--role", "web", "--urls", "http://127.0.0.1:0"], options);
        await app.StartAsync(ct);

        Assert.IsNotType<RedisRealtimeBackplane>(app.Services.GetRequiredService<IRealtimeBackplane>());
        Assert.IsNotType<RedisCacheStore>(app.Services.GetRequiredService<IKernCacheStore>());
        Assert.IsNotType<RedisRateLimitStore>(app.Services.GetRequiredService<IRateLimitStore>());
        Assert.IsNotType<RedisAuthSessionStore>(app.Services.GetRequiredService<IAuthSessionStore>());
        Assert.IsNotType<RedisLockStore>(app.Services.GetRequiredService<ILockStore>());
        Assert.IsNotType<RedisIdempotencyStore>(app.Services.GetRequiredService<IIdempotencyStore>());

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task Playground_MultiNodeRedis_SupportsRealtimeFanoutAuthRevocationAndWorkerExecution()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string postgresAdmin = GetPostgresAdminConnectionString();
        string redisUrl = GetRedisConnectionString();
        string redisPrefix = $"apphost{Guid.NewGuid():N}";

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            postgresAdmin,
            MigratePlaygroundAsync,
            ct);

        await using ServiceProvider httpServices = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        IHttpClientFactory httpClientFactory = httpServices.GetRequiredService<IHttpClientFactory>();
        using HttpClient httpClient = httpClientFactory.CreateClient();

        WebApplication? webA = null;
        WebApplication? webB = null;
        WebApplication? worker = null;

        try
        {
            webA = await StartPlaygroundNodeAsync("web", database.ConnectionString, redisUrl, redisPrefix, ct);
            webB = await StartPlaygroundNodeAsync("web", database.ConnectionString, redisUrl, redisPrefix, ct);
            worker = await StartPlaygroundNodeAsync("worker", database.ConnectionString, redisUrl, redisPrefix, ct);

            // Confirm Redis drivers replaced PostgreSQL/in-memory defaults on every node.
            Assert.IsType<RedisRealtimeBackplane>(webA.Services.GetRequiredService<IRealtimeBackplane>());
            Assert.IsType<RedisRealtimeBackplane>(webB.Services.GetRequiredService<IRealtimeBackplane>());
            Assert.IsType<RedisAuthSessionStore>(webA.Services.GetRequiredService<IAuthSessionStore>());
            Assert.IsType<RedisAuthSessionStore>(webB.Services.GetRequiredService<IAuthSessionStore>());
            Assert.IsType<RedisCacheStore>(worker.Services.GetRequiredService<IKernCacheStore>());

            Uri webAUri = new(webA.Urls.First());
            Uri webBUri = new(webB.Urls.First());
            Uri workerUri = new(worker.Urls.First());

            Assert.Equal(HttpStatusCode.OK, (await httpClient.GetAsync(new Uri(webAUri, "/up"), ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await httpClient.GetAsync(new Uri(webBUri, "/up"), ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await httpClient.GetAsync(new Uri(workerUri, "/up"), ct)).StatusCode);

            // Ensure web-b's Redis Pub/Sub subscription is active before web-a broadcasts.
            await using IAsyncDisposable readySubscription = await webB.Services
                .GetRequiredService<IRealtimeBackplane>()
                .SubscribeAsync(static (_, _) => ValueTask.CompletedTask, ct);

            // 1. Cross-node realtime fan-out: subscribe on web-b, mutate on web-a.
            await using HubConnection tasksConnection = new HubConnectionBuilder()
                .WithUrl(new Uri(webBUri, "/_kern/realtime"))
                .Build();

            Channel<RealtimeClientEvent> taskEvents = Channel.CreateUnbounded<RealtimeClientEvent>();
            using IDisposable taskHandler = tasksConnection.On<RealtimeClientEvent>(
                KernRealtimeHub.ClientEventMethod,
                evt => taskEvents.Writer.TryWrite(evt));

            await tasksConnection.StartAsync(ct);
            await tasksConnection.InvokeAsync("Subscribe", "tasks", ct);

            string taskTitle = $"Aspire Multi-Node Task {Guid.NewGuid():N}";
            int createdTaskId;
            using (HttpResponseMessage createResponse = await httpClient.PostAsJsonAsync(
                new Uri(webAUri, "/api/tasks"),
                new { title = taskTitle, notes = "Verifies Redis fan-out and worker execution." },
                ct))
            {
                Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
                using JsonDocument createdDoc = await ReadJsonAsync(createResponse, ct);
                createdTaskId = createdDoc.RootElement.GetProperty("id").GetInt32();
            }

            RealtimeClientEvent receivedEvent = await ReadMatchingEventAsync(
                taskEvents.Reader,
                static evt => string.Equals(evt.Channel, "tasks", StringComparison.Ordinal),
                _eventTimeout,
                ct);
            Assert.Equal("tasks", receivedEvent.Channel);
            await tasksConnection.StopAsync(ct);

            // 2. Worker processes queued AuditTaskCreatedJob dispatched from web-a (not web-a/web-b).
            ITaskAuditLog workerAuditLog = worker.Services.GetRequiredService<ITaskAuditLog>();
            ITaskAuditLog webAAuditLog = webA.Services.GetRequiredService<ITaskAuditLog>();
            ITaskAuditLog webBAuditLog = webB.Services.GetRequiredService<ITaskAuditLog>();
            await WaitUntilAsync(
                () => workerAuditLog.GetEntries().Any(entry => entry.TaskId == createdTaskId),
                _workerTimeout,
                "Timed out waiting for worker node to process AuditTaskCreatedJob.",
                ct);
            Assert.Empty(webAAuditLog.GetEntries());
            Assert.Empty(webBAuditLog.GetEntries());

            // 3. Cross-node auth revocation (Rule 15): sign in on web-a, connect SignalR on web-b, logout on web-a.
            string cookieHeader;
            using (HttpResponseMessage loginResponse = await httpClient.PostAsJsonAsync(
                new Uri(webAUri, "/api/auth/login"),
                new { email = PlaygroundUserStore.DemoEmail, password = "kern-demo-pass" },
                ct))
            {
                Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
                cookieHeader = ExtractCookiePair(loginResponse);
            }

            Assert.Equal(HttpStatusCode.OK, await GetStatusWithCookieAsync(httpClient, new Uri(webBUri, "/api/auth/me"), cookieHeader, ct));

            await using HubConnection authConnection = new HubConnectionBuilder()
                .WithUrl(new Uri(webBUri, "/_kern/realtime"), options =>
                {
                    options.Headers.Add("Cookie", cookieHeader);
                })
                .Build();

            TaskCompletionSource closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            authConnection.Closed += _ =>
            {
                closedTcs.TrySetResult();
                return Task.CompletedTask;
            };

            await authConnection.StartAsync(ct);
            await authConnection.InvokeAsync("Subscribe", "users:demo-user", ct);

            using (HttpRequestMessage logoutRequest = new(HttpMethod.Post, new Uri(webAUri, "/api/auth/logout")))
            {
                logoutRequest.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                using HttpResponseMessage logoutResponse = await httpClient.SendAsync(logoutRequest, ct);
                Assert.Equal(HttpStatusCode.OK, logoutResponse.StatusCode);
            }

            await closedTcs.Task.WaitAsync(_eventTimeout, ct);
            Assert.Equal(
                HttpStatusCode.Unauthorized,
                await GetStatusWithCookieAsync(httpClient, new Uri(webBUri, "/api/auth/me"), cookieHeader, ct));
        }
        finally
        {
            if (worker is not null)
            {
                await worker.StopAsync(CancellationToken.None);
                await worker.DisposeAsync();
            }

            if (webB is not null)
            {
                await webB.StopAsync(CancellationToken.None);
                await webB.DisposeAsync();
            }

            if (webA is not null)
            {
                await webA.StopAsync(CancellationToken.None);
                await webA.DisposeAsync();
            }

            await CleanupRedisPrefixAsync(redisUrl, redisPrefix);
        }
    }

    private static async Task<WebApplication> StartPlaygroundNodeAsync(
        string role,
        string databaseUrl,
        string redisUrl,
        string redisPrefix,
        CancellationToken cancellationToken)
    {
        KernOptions options = AppOptions.Create(databaseUrl, redisUrl, redisPrefix);
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static builder =>
        {
            builder.Environment.EnvironmentName = Environments.Development;
            builder.Environment.ApplicationName = "Kern.Playground";
        };
        WebApplication app = KernApp.Build(["--role", role, "--urls", "http://127.0.0.1:0"], options);
        await app.StartAsync(cancellationToken);
        return app;
    }

    private static async Task MigratePlaygroundAsync(string connectionString, CancellationToken cancellationToken)
    {
        DbContextOptions<PlaygroundDbContext> dbOptions = new DbContextOptionsBuilder<PlaygroundDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        await using PlaygroundDbContext dbContext = new(dbOptions);
        await dbContext.Database.MigrateAsync(cancellationToken);
    }

    private static async Task<RealtimeClientEvent> ReadMatchingEventAsync(
        ChannelReader<RealtimeClientEvent> reader,
        Func<RealtimeClientEvent, bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        while (await reader.WaitToReadAsync(timeoutCts.Token))
        {
            while (reader.TryRead(out RealtimeClientEvent? evt))
            {
                if (predicate(evt))
                {
                    return evt;
                }
            }
        }

        throw new TimeoutException("Did not receive expected realtime event before timeout.");
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan timeout,
        string message,
        CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(50));
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        while (!condition())
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(timeoutCts.Token))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(message);
            }
        }
    }

    private static async Task<HttpStatusCode> GetStatusWithCookieAsync(
        HttpClient client,
        Uri uri,
        string cookieHeader,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        return response.StatusCode;
    }

    private static string ExtractCookiePair(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values));
        string setCookie = values.First();
        int semicolonIndex = setCookie.IndexOf(';', StringComparison.Ordinal);
        return semicolonIndex >= 0 ? setCookie[..semicolonIndex] : setCookie;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static async Task CleanupRedisPrefixAsync(string redisUrl, string prefix)
    {
        try
        {
            await using ConnectionMultiplexer multiplexer = await ConnectionMultiplexer.ConnectAsync(redisUrl);
            IDatabase db = multiplexer.GetDatabase();
            foreach (System.Net.EndPoint endPoint in multiplexer.GetEndPoints())
            {
                IServer server = multiplexer.GetServer(endPoint);
                if (!server.IsConnected || server.IsReplica)
                {
                    continue;
                }

                await foreach (RedisKey key in server.KeysAsync(pattern: $"*{prefix}*"))
                {
                    _ = await db.KeyDeleteAsync(key);
                }
            }
        }
#pragma warning disable CA1031 // Best-effort cleanup of isolated test prefix in shared local Redis.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static string GetPostgresAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") is { Length: > 0 } configured
            ? configured
            : _defaultPostgresConnectionString;

    private static string GetRedisConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL") is { Length: > 0 } configured
            ? configured
            : _defaultRedisConnectionString;

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kern.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root (Kern.slnx).");
    }
}
