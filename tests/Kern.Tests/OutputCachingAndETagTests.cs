using System.Net;
using Kern.Cache;
using Kern.Cache.Commands;
using Kern.Cache.OutputCache;
using Kern.Cache.Stores;
using Kern.Core;
using Kern.Core.Http;
using Kern.Data.Testing;
using Kern.Redis.Drivers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class OutputCachingAndETagTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryStore = "memory";
    private const string _postgresStore = "postgres";
    private const string _redisStore = "redis";

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task KernOutputCacheStore_RoundTripsAndEvictsByTagAcrossDrivers(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        KernOutputCacheStore store = new(harness.Store);

        byte[] payloadA = "payload-a"u8.ToArray();
        byte[] payloadB = "payload-b"u8.ToArray();

        await store.SetAsync("key-a", payloadA, ["tasks", "stats"], TimeSpan.FromMinutes(5), ct);
        await store.SetAsync("key-b", payloadB, ["other"], TimeSpan.FromMinutes(5), ct);

        Assert.Equal(payloadA, await store.GetAsync("key-a", ct));
        Assert.Equal(payloadB, await store.GetAsync("key-b", ct));

        // Evict "tasks" -> key-a becomes a miss while key-b remains a hit.
        await store.EvictByTagAsync("tasks", ct);
        Assert.Null(await store.GetAsync("key-a", ct));
        Assert.Equal(payloadB, await store.GetAsync("key-b", ct));

        // Re-storing under the new tag epoch succeeds and is readable again.
        byte[] payloadA2 = "payload-a-v2"u8.ToArray();
        await store.SetAsync("key-a", payloadA2, ["tasks", "stats"], TimeSpan.FromMinutes(5), ct);
        Assert.Equal(payloadA2, await store.GetAsync("key-a", ct));
    }

    [Fact]
    public async Task OutputCacheMiddleware_CachesPublicResponsesEvictsViaCli_AndSkipsAuthenticatedRequests()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int hits = 0;

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernCachePackage());
        options.Routes.Api = api =>
        {
            api.MapGet("/summary", () => Results.Ok(new { count = Interlocked.Increment(ref hits) }))
                .CacheOutput(static p => p.Expire(TimeSpan.FromMinutes(1)).Tag("summary"));
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        // First anonymous request populates cache; second hits cache without invoking handler.
        string first = await (await client.GetAsync(new Uri("/api/summary", UriKind.Relative), ct)).Content.ReadAsStringAsync(ct);
        string second = await (await client.GetAsync(new Uri("/api/summary", UriKind.Relative), ct)).Content.ReadAsStringAsync(ct);
        Assert.Equal(first, second);
        Assert.Equal(1, hits);

        // Authenticated request (Authorization header) bypasses output cache (Rule 14).
        using HttpRequestMessage authReq = new(HttpMethod.Get, new Uri("/api/summary", UriKind.Relative));
        authReq.Headers.Add("Authorization", "Bearer dummy-token");
        _ = await client.SendAsync(authReq, ct);
        Assert.Equal(2, hits);

        // CLI cache:evict invalidates the tag cleanly.
        TestConsole console = new();
        TimeProvider clock = app.Services.GetRequiredService<TimeProvider>();
        Assert.Equal(1, await new CacheEvictCommand().ExecuteAsync(
            new KernCommandContext(app, [], console, [], clock, options), ct));
        Assert.Equal(0, await new CacheEvictCommand().ExecuteAsync(
            new KernCommandContext(app, ["summary"], console, [], clock, options), ct));

        string afterEvict = await (await client.GetAsync(new Uri("/api/summary", UriKind.Relative), ct)).Content.ReadAsStringAsync(ct);
        Assert.NotEqual(first, afterEvict);
        Assert.Equal(3, hits);
    }

    [Fact]
    public async Task WithWeakETag_EmitsWeakETagReturns304OnMatch_AndSkipsSetCookieResponses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int version = 1;

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Routes.Api = api =>
        {
            api.MapGet("/doc", () => Results.Ok(new { version }))
                .WithWeakETag();
            api.MapGet("/with-cookie", (HttpContext ctx) =>
            {
                ctx.Response.Cookies.Append("session", "abc");
                return Results.Ok(new { ok = true });
            }).WithWeakETag();
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        HttpResponseMessage first = await client.GetAsync(new Uri("/api/doc", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        string? etag = first.Headers.ETag?.ToString();
        Assert.NotNull(etag);
        Assert.StartsWith("W/\"", etag, StringComparison.Ordinal);

        // Matching If-None-Match returns 304 Not Modified with empty body.
        using HttpRequestMessage condReq = new(HttpMethod.Get, new Uri("/api/doc", UriKind.Relative));
        condReq.Headers.TryAddWithoutValidation("If-None-Match", etag);
        HttpResponseMessage notModified = await client.SendAsync(condReq, ct);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Empty(await notModified.Content.ReadAsByteArrayAsync(ct));

        // Changing content produces a new ETag and returns 200 OK.
        version = 2;
        using HttpRequestMessage staleReq = new(HttpMethod.Get, new Uri("/api/doc", UriKind.Relative));
        staleReq.Headers.TryAddWithoutValidation("If-None-Match", etag);
        HttpResponseMessage refreshed = await client.SendAsync(staleReq, ct);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.NotEqual(etag, refreshed.Headers.ETag?.ToString());

        // Response with Set-Cookie is never tagged (Rule 14).
        HttpResponseMessage cookieResp = await client.GetAsync(new Uri("/api/with-cookie", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, cookieResp.StatusCode);
        Assert.Null(cookieResp.Headers.ETag);
    }

    private static async Task<StoreHarness> CreateStoreAsync(string storeKind, CancellationToken ct)
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        KernCacheOptions cacheOptions = new() { KeyPrefix = $"oc_{Guid.NewGuid():N}" };

        if (string.Equals(storeKind, _memoryStore, StringComparison.Ordinal))
        {
            InMemoryCacheStore mem = new(cacheOptions, clock);
            await mem.EnsureSchemaAsync(ct);
            return new StoreHarness(mem, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase db = await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct);
            PostgresCacheStore pg = new(db.ConnectionString, cacheOptions, clock, useClientClock: true);
            await pg.EnsureSchemaAsync(ct);
            return new StoreHarness(pg, pg, db);
        }

        if (string.Equals(storeKind, _redisStore, StringComparison.Ordinal))
        {
            string? redisUrl = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
            Assert.SkipWhen(string.IsNullOrWhiteSpace(redisUrl), "KERN_TEST_REDIS_URL not set.");
            RedisCacheStore redis = new(redisUrl!, cacheOptions, clock, cacheOptions.KeyPrefix!, useClientClock: true);
            await redis.EnsureSchemaAsync(ct);
            return new StoreHarness(redis, redis, null);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind));
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class StoreHarness(
        IKernCacheStore store,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? dbDisposable) : IAsyncDisposable
    {
        public IKernCacheStore Store { get; } = store;

        public async ValueTask DisposeAsync()
        {
            if (storeDisposable is not null)
            {
                await storeDisposable.DisposeAsync();
            }

            if (dbDisposable is not null)
            {
                await dbDisposable.DisposeAsync();
            }
        }
    }
}
