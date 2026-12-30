using System.Text.Json;
using Kern.Inertia;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using InertiaApi = Kern.Inertia.Inertia;

namespace Kern.Tests;

public sealed class InertiaPropsTests
{
    private const string _inertiaHeader = "X-Inertia";
    private const string _partialComponentHeader = "X-Inertia-Partial-Component";
    private const string _partialDataHeader = "X-Inertia-Partial-Data";
    private const string _partialExceptHeader = "X-Inertia-Partial-Except";
    private const string _resetHeader = "X-Inertia-Reset";
    private const string _exceptOnceHeader = "X-Inertia-Except-Once-Props";

    private static readonly string[] _expectedAnalyticsGroup = ["metrics"];
    private static readonly string[] _expectedMergeProps = ["feed"];
    private static readonly string[] _expectedPrependProps = ["alerts"];
    private static readonly string[] _expectedDeepMergeProps = ["filters"];
    private static readonly string[] _expectedMatchPropsOn = ["feed.id"];
    private static readonly string[] _sampleFeed = ["a", "b"];
    private static readonly string[] _sampleAlerts = ["warn"];
    private static readonly string[] _samplePlans = ["free", "pro"];

    [Fact]
    public async Task SharedAndPageProps_OverrideExactKeyAndDeepMergeDottedKey()
    {
        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
                options.Share = static (_, _) => Task.FromResult(new InertiaProps
                {
                    ["appName"] = "Shared App",
                    ["auth"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["user"] = "alice",
                        ["role"] = "admin",
                    },
                });
            },
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/page", static () => InertiaApi.Render(
                    "Home",
                    new InertiaProps
                    {
                        ["appName"] = "Page Override",
                        ["auth.can"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["edit"] = true,
                        },
                    }));
            });

        HttpClient client = app.GetTestClient();
        using HttpRequestMessage request = CreateInertiaRequest("/page");
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        using JsonDocument doc = await ReadJsonAsync(response);

        JsonElement props = doc.RootElement.GetProperty("props");
        Assert.Equal("Page Override", props.GetProperty("appName").GetString());

        JsonElement auth = props.GetProperty("auth");
        Assert.Equal("alice", auth.GetProperty("user").GetString());
        Assert.Equal("admin", auth.GetProperty("role").GetString());
        Assert.True(auth.GetProperty("can").GetProperty("edit").GetBoolean());
    }

    [Fact]
    public async Task AlwaysProp_IncludedOnInitialAndPartialReloadWithoutBeingRequested()
    {
        await using WebApplication app = await StartTestAppAsync(
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/always", static () => InertiaApi.Render(
                    "AlwaysPage",
                    new InertiaProps
                    {
                        ["flash"] = InertiaApi.Always("saved"),
                        ["other"] = "value",
                    }));
            });

        HttpClient client = app.GetTestClient();

        using HttpRequestMessage initialRequest = CreateInertiaRequest("/always");
        using HttpResponseMessage initialResponse = await client.SendAsync(
            initialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument initialDoc = await ReadJsonAsync(initialResponse);
        Assert.Equal("saved", initialDoc.RootElement.GetProperty("props").GetProperty("flash").GetString());

        using HttpRequestMessage partialRequest = CreatePartialRequest("/always", "AlwaysPage", partialData: "other");
        using HttpResponseMessage partialResponse = await client.SendAsync(
            partialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument partialDoc = await ReadJsonAsync(partialResponse);
        JsonElement partialProps = partialDoc.RootElement.GetProperty("props");
        Assert.Equal("saved", partialProps.GetProperty("flash").GetString());
        Assert.Equal("value", partialProps.GetProperty("other").GetString());
    }

    [Fact]
    public async Task OptionalProp_ExcludedInitiallyAndEvaluatedOnceWhenRequested()
    {
        int calls = 0;

        await using WebApplication app = await StartTestAppAsync(
            mapEndpoints: endpoints =>
            {
                endpoints.MapGet("/optional", () => InertiaApi.Render(
                    "OptionalPage",
                    new InertiaProps
                    {
                        ["details"] = InertiaApi.Optional(() =>
                        {
                            calls++;
                            return "expensive-details";
                        }),
                        ["title"] = "Main",
                    }));
            });

        HttpClient client = app.GetTestClient();

        using HttpRequestMessage initialRequest = CreateInertiaRequest("/optional");
        using HttpResponseMessage initialResponse = await client.SendAsync(
            initialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument initialDoc = await ReadJsonAsync(initialResponse);
        Assert.False(initialDoc.RootElement.GetProperty("props").TryGetProperty("details", out _));
        Assert.Equal(0, calls);

        using HttpRequestMessage partialRequest = CreatePartialRequest("/optional", "OptionalPage", partialData: "details");
        using HttpResponseMessage partialResponse = await client.SendAsync(
            partialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument partialDoc = await ReadJsonAsync(partialResponse);
        Assert.Equal("expensive-details", partialDoc.RootElement.GetProperty("props").GetProperty("details").GetString());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task LazyProp_IncludedInitiallyAndSkippedWhenNotRequestedInPartialReload()
    {
        int calls = 0;

        await using WebApplication app = await StartTestAppAsync(
            mapEndpoints: endpoints =>
            {
                endpoints.MapGet("/lazy", () => InertiaApi.Render(
                    "LazyPage",
                    new InertiaProps
                    {
                        ["summary"] = InertiaApi.Lazy(() =>
                        {
                            calls++;
                            return "computed-summary";
                        }),
                        ["title"] = "Main",
                    }));
            });

        HttpClient client = app.GetTestClient();

        using HttpRequestMessage initialRequest = CreateInertiaRequest("/lazy");
        using HttpResponseMessage initialResponse = await client.SendAsync(
            initialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument initialDoc = await ReadJsonAsync(initialResponse);
        Assert.Equal("computed-summary", initialDoc.RootElement.GetProperty("props").GetProperty("summary").GetString());
        Assert.Equal(1, calls);

        using HttpRequestMessage partialRequest = CreatePartialRequest("/lazy", "LazyPage", partialData: "title");
        using HttpResponseMessage partialResponse = await client.SendAsync(
            partialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument partialDoc = await ReadJsonAsync(partialResponse);
        Assert.False(partialDoc.RootElement.GetProperty("props").TryGetProperty("summary", out _));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DeferProp_ListsDeferredGroupInitiallyAndEvaluatesOnPartialReload()
    {
        int calls = 0;

        await using WebApplication app = await StartTestAppAsync(
            mapEndpoints: endpoints =>
            {
                endpoints.MapGet("/defer", () => InertiaApi.Render(
                    "DeferPage",
                    new InertiaProps
                    {
                        ["metrics"] = InertiaApi.Defer(
                            () =>
                            {
                                calls++;
                                return 42;
                            },
                            group: "analytics"),
                        ["title"] = "Dashboard",
                    }));
            });

        HttpClient client = app.GetTestClient();

        using HttpRequestMessage initialRequest = CreateInertiaRequest("/defer");
        using HttpResponseMessage initialResponse = await client.SendAsync(
            initialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument initialDoc = await ReadJsonAsync(initialResponse);
        JsonElement root = initialDoc.RootElement;
        Assert.False(root.GetProperty("props").TryGetProperty("metrics", out _));
        Assert.Equal(0, calls);
        Assert.Equal(_expectedAnalyticsGroup, ReadStringArray(root.GetProperty("deferredProps").GetProperty("analytics")));

        using HttpRequestMessage partialRequest = CreatePartialRequest("/defer", "DeferPage", partialData: "metrics");
        using HttpResponseMessage partialResponse = await client.SendAsync(
            partialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument partialDoc = await ReadJsonAsync(partialResponse);
        Assert.Equal(42, partialDoc.RootElement.GetProperty("props").GetProperty("metrics").GetInt32());
        Assert.Equal(1, calls);
        Assert.False(partialDoc.RootElement.TryGetProperty("deferredProps", out _));
    }

    [Fact]
    public async Task MergeMetadata_EmitsModesAndMatchOnAndRespectsResetHeader()
    {
        await using WebApplication app = await StartTestAppAsync(
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/merge", static () => InertiaApi.Render(
                    "MergePage",
                    new InertiaProps
                    {
                        ["feed"] = InertiaApi.Merge(_sampleFeed).MatchOn("id"),
                        ["alerts"] = InertiaApi.Merge(_sampleAlerts).Prepend(),
                        ["filters"] = InertiaApi.DeepMerge(new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["status"] = "open",
                        }),
                    }));
            });

        HttpClient client = app.GetTestClient();

        using HttpRequestMessage initialRequest = CreateInertiaRequest("/merge");
        using HttpResponseMessage initialResponse = await client.SendAsync(
            initialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument initialDoc = await ReadJsonAsync(initialResponse);
        JsonElement root = initialDoc.RootElement;
        Assert.Equal(_expectedMergeProps, ReadStringArray(root.GetProperty("mergeProps")));
        Assert.Equal(_expectedPrependProps, ReadStringArray(root.GetProperty("prependProps")));
        Assert.Equal(_expectedDeepMergeProps, ReadStringArray(root.GetProperty("deepMergeProps")));
        Assert.Equal(_expectedMatchPropsOn, ReadStringArray(root.GetProperty("matchPropsOn")));

        using HttpRequestMessage resetRequest = CreatePartialRequest("/merge", "MergePage", partialData: "feed,alerts,filters");
        resetRequest.Headers.Add(_resetHeader, "feed,alerts");
        using HttpResponseMessage resetResponse = await client.SendAsync(
            resetRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument resetDoc = await ReadJsonAsync(resetResponse);
        JsonElement resetRoot = resetDoc.RootElement;
        Assert.False(resetRoot.TryGetProperty("mergeProps", out _));
        Assert.False(resetRoot.TryGetProperty("prependProps", out _));
        Assert.False(resetRoot.TryGetProperty("matchPropsOn", out _));
        Assert.Equal(_expectedDeepMergeProps, ReadStringArray(resetRoot.GetProperty("deepMergeProps")));
    }

    [Fact]
    public async Task OnceProp_EmitsDeterministicExpiresAtAndRespectsExceptOnceAndFresh()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        FakeTimeProvider fakeTime = new(now);
        TimeSpan ttl = TimeSpan.FromMinutes(15);
        long expectedExpiresAt = now.Add(ttl).ToUnixTimeMilliseconds();

        await using WebApplication app = await StartTestAppAsync(
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(fakeTime);
            },
            mapEndpoints: endpoints =>
            {
                endpoints.MapGet("/once", () => InertiaApi.Render(
                    "OncePage",
                    new InertiaProps
                    {
                        ["plans"] = InertiaApi.Once(_samplePlans, ttl: ttl),
                        ["freshToken"] = InertiaApi.Once("tok-1", key: "token-key", ttl: ttl).Fresh(),
                    }));
            });

        HttpClient client = app.GetTestClient();

        using HttpRequestMessage initialRequest = CreateInertiaRequest("/once");
        using HttpResponseMessage initialResponse = await client.SendAsync(
            initialRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument initialDoc = await ReadJsonAsync(initialResponse);
        JsonElement onceProps = initialDoc.RootElement.GetProperty("onceProps");
        Assert.Equal("plans", onceProps.GetProperty("plans").GetProperty("prop").GetString());
        Assert.Equal(expectedExpiresAt, onceProps.GetProperty("plans").GetProperty("expiresAt").GetInt64());
        Assert.Equal("freshToken", onceProps.GetProperty("token-key").GetProperty("prop").GetString());

        using HttpRequestMessage skippedRequest = CreateInertiaRequest("/once");
        skippedRequest.Headers.Add(_exceptOnceHeader, "plans,token-key");
        using HttpResponseMessage skippedResponse = await client.SendAsync(
            skippedRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument skippedDoc = await ReadJsonAsync(skippedResponse);
        JsonElement skippedProps = skippedDoc.RootElement.GetProperty("props");
        Assert.False(skippedProps.TryGetProperty("plans", out _));
        Assert.Equal("tok-1", skippedProps.GetProperty("freshToken").GetString());

        using HttpRequestMessage explicitRequest = CreatePartialRequest("/once", "OncePage", partialData: "plans");
        explicitRequest.Headers.Add(_exceptOnceHeader, "plans");
        using HttpResponseMessage explicitResponse = await client.SendAsync(
            explicitRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument explicitDoc = await ReadJsonAsync(explicitResponse);
        Assert.True(explicitDoc.RootElement.GetProperty("props").TryGetProperty("plans", out _));
    }

    [Fact]
    public async Task PartialExcept_ExcludesListedProps()
    {
        await using WebApplication app = await StartTestAppAsync(
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/except", static () => InertiaApi.Render(
                    "ExceptPage",
                    new InertiaProps
                    {
                        ["keep"] = "yes",
                        ["drop"] = "no",
                    }));
            });

        HttpClient client = app.GetTestClient();
        using HttpRequestMessage request = CreatePartialRequest("/except", "ExceptPage", partialExcept: "drop");
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        using JsonDocument doc = await ReadJsonAsync(response);

        JsonElement props = doc.RootElement.GetProperty("props");
        Assert.Equal("yes", props.GetProperty("keep").GetString());
        Assert.False(props.TryGetProperty("drop", out _));
    }

    private static async Task<WebApplication> StartTestAppAsync(
        Action<KernInertiaOptions>? configureInertia = null,
        Action<IServiceCollection>? configureServices = null,
        Action<WebApplication>? mapEndpoints = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        configureServices?.Invoke(builder.Services);
        builder.Services.AddKernInertia(configureInertia ?? (static options =>
        {
            options.UseVite = false;
            options.HeadTags = static _ => "";
            options.Version = static _ => "v1";
        }));

        WebApplication app = builder.Build();
        app.UseKernInertia();
        mapEndpoints?.Invoke(app);

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static HttpRequestMessage CreateInertiaRequest(string path)
    {
        HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add(_inertiaHeader, "true");
        return request;
    }

    private static HttpRequestMessage CreatePartialRequest(
        string path,
        string component,
        string? partialData = null,
        string? partialExcept = null)
    {
        HttpRequestMessage request = CreateInertiaRequest(path);
        request.Headers.Add(_partialComponentHeader, component);
        if (partialData is not null)
        {
            request.Headers.Add(_partialDataHeader, partialData);
        }

        if (partialExcept is not null)
        {
            request.Headers.Add(_partialExceptHeader, partialExcept);
        }

        return request;
    }

    private static string[] ReadStringArray(JsonElement element) =>
        [.. element.EnumerateArray().Select(static item => item.GetString() ?? string.Empty)];

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return JsonDocument.Parse(body);
    }
}
