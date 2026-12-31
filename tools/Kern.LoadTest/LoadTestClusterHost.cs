using Kern.Core;
using Kern.Data.Testing;
using Kern.Playground.Bootstrap;
using Kern.Playground.Data;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Kern.LoadTest;

public sealed class LoadTestClusterHost : IAsyncDisposable
{
    private readonly KernPostgresTestDatabase _database;
    private readonly string _redisUrl;
    private readonly string _redisPrefix;
    private readonly WebApplication _webA;
    private readonly WebApplication _webB;
    private readonly WebApplication _worker;
    private int _disposed;

    private LoadTestClusterHost(
        KernPostgresTestDatabase database,
        string redisUrl,
        string redisPrefix,
        WebApplication webA,
        WebApplication webB,
        WebApplication worker,
        IReadOnlyList<Uri> webUrls,
        Uri workerUrl)
    {
        _database = database;
        _redisUrl = redisUrl;
        _redisPrefix = redisPrefix;
        _webA = webA;
        _webB = webB;
        _worker = worker;
        WebUrls = webUrls;
        WorkerUrl = workerUrl;
    }

    public string ConnectionString => _database.ConnectionString;

    public IReadOnlyList<Uri> WebUrls { get; }

    public Uri WorkerUrl { get; }

    public WebApplication WebA => _webA;

    public WebApplication WebB => _webB;

    public WebApplication Worker => _worker;

    public static async Task<LoadTestClusterHost> StartAsync(
        string postgresAdminConnectionString,
        string redisConnectionString,
        HttpClient healthClient,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(postgresAdminConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(redisConnectionString);
        ArgumentNullException.ThrowIfNull(healthClient);

        (string playgroundRoot, string playgroundWwwRoot) = LocatePlaygroundRoots();
        string manifestPath = Path.Combine(playgroundWwwRoot, "build", ".vite", "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new InvalidOperationException(
                "Playground Vite manifest was not found at 'samples/Kern.Playground/wwwroot/build/.vite/manifest.json'. " +
                "Run 'npm ci && npm run build' inside samples/Kern.Playground before running the load test.");
        }

        string redisPrefix = $"loadtest{Guid.NewGuid():N}";
        KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            postgresAdminConnectionString,
            MigratePlaygroundAsync,
            cancellationToken);

        WebApplication? webA = null;
        WebApplication? webB = null;
        WebApplication? worker = null;

        try
        {
            webA = await StartNodeAsync("web", database.ConnectionString, redisConnectionString, redisPrefix, playgroundRoot, playgroundWwwRoot, cancellationToken);
            webB = await StartNodeAsync("web", database.ConnectionString, redisConnectionString, redisPrefix, playgroundRoot, playgroundWwwRoot, cancellationToken);
            worker = await StartNodeAsync("worker", database.ConnectionString, redisConnectionString, redisPrefix, playgroundRoot, playgroundWwwRoot, cancellationToken);

            Uri webAUri = NormalizeBaseUri(webA.Urls.First());
            Uri webBUri = NormalizeBaseUri(webB.Urls.First());
            Uri workerUri = NormalizeBaseUri(worker.Urls.First());

            await WaitForHealthAsync(healthClient, webAUri, cancellationToken);
            await WaitForHealthAsync(healthClient, webBUri, cancellationToken);
            await WaitForHealthAsync(healthClient, workerUri, cancellationToken);

            // Confirm web-b's Redis Pub/Sub subscription is active before web-a broadcasts.
            await using IAsyncDisposable readySub = await webB.Services
                .GetRequiredService<IRealtimeBackplane>()
                .SubscribeAsync(static (_, _) => ValueTask.CompletedTask, cancellationToken);

            return new LoadTestClusterHost(
                database,
                redisConnectionString,
                redisPrefix,
                webA,
                webB,
                worker,
                [webAUri, webBUri],
                workerUri);
        }
        catch
        {
            await StopAndDisposeNodeAsync(worker);
            await StopAndDisposeNodeAsync(webB);
            await StopAndDisposeNodeAsync(webA);
            await CleanupRedisPrefixAsync(redisConnectionString, redisPrefix);
            await database.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAndDisposeNodeAsync(_worker);
        await StopAndDisposeNodeAsync(_webB);
        await StopAndDisposeNodeAsync(_webA);
        await CleanupRedisPrefixAsync(_redisUrl, _redisPrefix);
        await _database.DisposeAsync();
    }

    private static async Task<WebApplication> StartNodeAsync(
        string role,
        string databaseUrl,
        string redisUrl,
        string redisPrefix,
        string playgroundRoot,
        string playgroundWwwRoot,
        CancellationToken cancellationToken)
    {
        KernOptions options = AppOptions.Create(databaseUrl, redisUrl, redisPrefix);
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = builder =>
        {
            builder.Environment.EnvironmentName = Environments.Development;
            builder.Environment.ApplicationName = "Kern.Playground";
            builder.Environment.ContentRootPath = playgroundRoot;
            builder.Environment.WebRootPath = playgroundWwwRoot;
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Logging.AddFilter(static (_, level) => level >= LogLevel.Warning);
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

    private static async Task WaitForHealthAsync(
        HttpClient client,
        Uri baseUri,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri(baseUri, "up"), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Cluster node failed liveness check at '/up' with HTTP {(int)response.StatusCode}.");
        }
    }

    private static async Task StopAndDisposeNodeAsync(WebApplication? app)
    {
        if (app is null)
        {
            return;
        }

        try
        {
            await app.StopAsync(CancellationToken.None);
        }
#pragma warning disable CA1031 // Best-effort shutdown of ephemeral load-test cluster nodes.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            await app.DisposeAsync();
        }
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
#pragma warning disable CA1031 // Best-effort cleanup of isolated prefix in shared Redis.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static Uri NormalizeBaseUri(string rawUrl)
    {
        Uri uri = new(rawUrl);
        return new Uri(uri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + "/");
    }

    private static (string PlaygroundRoot, string PlaygroundWwwRoot) LocatePlaygroundRoots()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "samples", "Kern.Playground");
            if (File.Exists(Path.Combine(candidate, "Kern.Playground.csproj")))
            {
                return (candidate, Path.Combine(candidate, "wwwroot"));
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate 'samples/Kern.Playground' relative to the executable.");
    }
}
