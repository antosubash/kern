using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kern.Inertia;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using InertiaApi = Kern.Inertia.Inertia;

namespace Kern.Tests;

public sealed partial class InertiaProtocolTests
{
    private const string _inertiaHeader = "X-Inertia";
    private const string _versionHeader = "X-Inertia-Version";
    private const string _locationHeader = "X-Inertia-Location";

    private static readonly string[] _mutatingMethods = ["PUT", "PATCH", "DELETE"];

    [GeneratedRegex("data-page=\"([^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex DataPageAttributePattern();

    [Fact]
    public async Task InitialHtmlVisit_ReturnsEncodedPageObjectAndVaryHeader()
    {
        const string xssPayload = "<script>alert(1)</script>";

        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
            },
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/posts", static () => InertiaApi.Render(
                    "Posts/Index",
                    new InertiaProps
                    {
                        ["title"] = xssPayload,
                    }));
            });

        HttpClient client = app.GetTestClient();
        using HttpResponseMessage response = await client.GetAsync(
            new Uri("/posts?page=2", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(_inertiaHeader, response.Headers.Vary);

        string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("<div id=\"app\" data-page=\"", html, StringComparison.Ordinal);

        Match match = DataPageAttributePattern().Match(html);
        Assert.True(match.Success, "Expected data-page attribute in HTML response.");

        string rawAttribute = match.Groups[1].Value;
        Assert.DoesNotContain("<script>", rawAttribute, StringComparison.OrdinalIgnoreCase);

        string decodedJson = WebUtility.HtmlDecode(rawAttribute);
        using JsonDocument doc = JsonDocument.Parse(decodedJson);
        JsonElement root = doc.RootElement;

        Assert.Equal("Posts/Index", root.GetProperty("component").GetString());
        Assert.Equal("/posts?page=2", root.GetProperty("url").GetString());
        Assert.Equal("v1", root.GetProperty("version").GetString());
        Assert.Equal(xssPayload, root.GetProperty("props").GetProperty("title").GetString());
    }

    [Fact]
    public async Task InertiaVisit_ReturnsJsonPayloadWithHeaders()
    {
        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
            },
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/dashboard", static () => InertiaApi.Render(
                    "Dashboard",
                    new InertiaProps
                    {
                        ["greeting"] = "hello",
                    }));
            });

        HttpClient client = app.GetTestClient();
        using HttpRequestMessage request = CreateInertiaRequest(HttpMethod.Get, "/dashboard?tab=overview", "v1");
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("true", GetSingleHeader(response, _inertiaHeader));
        Assert.Contains(_inertiaHeader, response.Headers.Vary);

        using JsonDocument doc = await ReadJsonAsync(response);
        JsonElement root = doc.RootElement;

        Assert.Equal("Dashboard", root.GetProperty("component").GetString());
        Assert.Equal("/dashboard?tab=overview", root.GetProperty("url").GetString());
        Assert.Equal("v1", root.GetProperty("version").GetString());
        Assert.Equal("hello", root.GetProperty("props").GetProperty("greeting").GetString());
    }

    [Fact]
    public async Task VersionMismatchOnGet_Returns409AndSkipsHandler()
    {
        bool handlerExecuted = false;

        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
            },
            mapEndpoints: endpoints =>
            {
                endpoints.MapGet("/items", () =>
                {
                    handlerExecuted = true;
                    return InertiaApi.Render("Items");
                });
            });

        HttpClient client = app.GetTestClient();
        using HttpRequestMessage request = CreateInertiaRequest(HttpMethod.Get, "/items?sort=asc", "old");
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("/items?sort=asc", GetSingleHeader(response, _locationHeader));
        Assert.False(handlerExecuted);
    }

    [Fact]
    public async Task MatchingVersionOnGet_ExecutesHandlerAndReturnsOk()
    {
        bool handlerExecuted = false;

        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
            },
            mapEndpoints: endpoints =>
            {
                endpoints.MapGet("/items", () =>
                {
                    handlerExecuted = true;
                    return InertiaApi.Render("Items");
                });
            });

        HttpClient client = app.GetTestClient();
        using HttpRequestMessage request = CreateInertiaRequest(HttpMethod.Get, "/items", "v1");
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(handlerExecuted);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task MutatingInertiaRedirect_Rewrites302To303SeeOther(string methodName)
    {
        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
            },
            mapEndpoints: static endpoints =>
            {
                endpoints.MapMethods(
                    "/resource",
                    _mutatingMethods,
                    static () => Results.Redirect("/target"));
            });

        HttpClient client = app.GetTestClient();
        using HttpRequestMessage request = CreateInertiaRequest(new HttpMethod(methodName), "/resource");
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/target", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Location_Returns409WithLocationHeader()
    {
        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
            },
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/external", static () => InertiaApi.Location(new Uri("https://example.com/auth")));
            });

        HttpClient client = app.GetTestClient();
        using HttpResponseMessage response = await client.GetAsync(
            new Uri("/external", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("https://example.com/auth", GetSingleHeader(response, _locationHeader));
    }

    [Fact]
    public void Location_WithEmptyUrl_ThrowsArgumentException()
    {
#pragma warning disable CA2234 // Explicitly tests validation on the string overload.
        Assert.Throws<ArgumentException>(static () => InertiaApi.Location(""));
        Assert.Throws<ArgumentException>(static () => InertiaApi.Location("   "));
#pragma warning restore CA2234
    }

    [Fact]
    public async Task RenderWithoutMiddleware_ThrowsInvalidOperationException()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddKernInertia(static options =>
        {
            options.UseVite = false;
            options.HeadTags = static _ => "";
            options.Version = static _ => "v1";
        });

        await using WebApplication app = builder.Build();
        app.MapGet("/missing-middleware", static () => InertiaApi.Render("Broken"));

        await app.StartAsync(TestContext.Current.CancellationToken);
        HttpClient client = app.GetTestClient();

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetAsync(
                new Uri("/missing-middleware", UriKind.Relative),
                TestContext.Current.CancellationToken));

        Assert.Contains("UseKernInertia", ex.Message, StringComparison.Ordinal);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ValidationErrors_AttachesDefaultAndNamedErrorBags()
    {
        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
            },
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/form", static (HttpContext context) =>
                {
                    InertiaApi.ValidationErrors(
                        context,
                        new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["email"] = ["Email is required."],
                        });
                    return InertiaApi.Render("Form");
                });

                endpoints.MapGet("/form-bag", static (HttpContext context) =>
                {
                    InertiaApi.ValidationErrors(
                        context,
                        new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["password"] = ["Password is too short."],
                        },
                        errorBag: "signup");
                    return InertiaApi.Render("Form");
                });
            });

        HttpClient client = app.GetTestClient();

        using HttpRequestMessage defaultRequest = CreateInertiaRequest(HttpMethod.Get, "/form");
        using HttpResponseMessage defaultResponse = await client.SendAsync(
            defaultRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument defaultDoc = await ReadJsonAsync(defaultResponse);
        JsonElement defaultErrors = defaultDoc.RootElement.GetProperty("props").GetProperty("errors");
        Assert.Equal("Email is required.", defaultErrors.GetProperty("email")[0].GetString());

        using HttpRequestMessage bagRequest = CreateInertiaRequest(HttpMethod.Get, "/form-bag");
        using HttpResponseMessage bagResponse = await client.SendAsync(
            bagRequest,
            TestContext.Current.CancellationToken);
        using JsonDocument bagDoc = await ReadJsonAsync(bagResponse);
        JsonElement signupBag = bagDoc.RootElement
            .GetProperty("props")
            .GetProperty("errors")
            .GetProperty("signup");
        Assert.Equal("Password is too short.", signupBag.GetProperty("password")[0].GetString());
    }

    [Fact]
    public async Task EncryptHistoryOption_EmitsEncryptHistoryTrueInPayload()
    {
        await using WebApplication app = await StartTestAppAsync(
            configureInertia: static options =>
            {
                options.UseVite = false;
                options.HeadTags = static _ => "";
                options.Version = static _ => "v1";
                options.EncryptHistory = true;
            },
            mapEndpoints: static endpoints =>
            {
                endpoints.MapGet("/secret", static () => InertiaApi.Render("Secret"));
            });

        HttpClient client = app.GetTestClient();
        using HttpRequestMessage request = CreateInertiaRequest(HttpMethod.Get, "/secret");
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = await ReadJsonAsync(response);
        Assert.True(doc.RootElement.GetProperty("encryptHistory").GetBoolean());
    }

    [Fact]
    public async Task PlaygroundHome_ReturnsHtmlWithHomeComponentAndBuiltViteAssets()
    {
        await using WebApplicationFactory<Program> factory = new();
        HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(
            new Uri("/", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);

        string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("/build/assets/", html, StringComparison.Ordinal);

        Match match = DataPageAttributePattern().Match(html);
        Assert.True(match.Success, "Expected data-page attribute in playground HTML response.");

        string decodedJson = WebUtility.HtmlDecode(match.Groups[1].Value);
        using JsonDocument doc = JsonDocument.Parse(decodedJson);
        Assert.Equal("Home", doc.RootElement.GetProperty("component").GetString());
    }

    [Fact]
    public async Task PlaygroundTasks_ReturnsInertiaJsonWithExpectedPropsAndDeferredMetadata()
    {
        await using WebApplicationFactory<Program> factory = new();
        HttpClient client = factory.CreateClient();

        using HttpRequestMessage request = CreateInertiaRequest(HttpMethod.Get, "/tasks");
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("true", GetSingleHeader(response, _inertiaHeader));

        using JsonDocument doc = await ReadJsonAsync(response);
        JsonElement root = doc.RootElement;
        JsonElement props = root.GetProperty("props");

        Assert.Equal("Tasks", root.GetProperty("component").GetString());
        Assert.True(props.TryGetProperty("tasks", out _));
        Assert.True(props.TryGetProperty("summary", out _));
        Assert.Equal("Kern Playground", props.GetProperty("appName").GetString());
        Assert.True(props.TryGetProperty("taskCount", out _));
        Assert.False(props.TryGetProperty("stats", out _));
        Assert.False(props.TryGetProperty("tips", out _));

        JsonElement defaultDeferred = root.GetProperty("deferredProps").GetProperty("default");
        Assert.Contains(
            defaultDeferred.EnumerateArray().Select(static item => item.GetString()),
            static key => string.Equals(key, "stats", StringComparison.Ordinal));
    }

    private static async Task<WebApplication> StartTestAppAsync(
        Action<KernInertiaOptions> configureInertia,
        Action<WebApplication> mapEndpoints)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddKernInertia(configureInertia);

        WebApplication app = builder.Build();
        app.UseKernInertia();
        mapEndpoints(app);

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static HttpRequestMessage CreateInertiaRequest(
        HttpMethod method,
        string path,
        string? version = null)
    {
        HttpRequestMessage request = new(method, new Uri(path, UriKind.Relative));
        request.Headers.Add(_inertiaHeader, "true");
        if (version is not null)
        {
            request.Headers.Add(_versionHeader, version);
        }

        return request;
    }

    private static string GetSingleHeader(HttpResponseMessage response, string headerName)
    {
        Assert.True(response.Headers.TryGetValues(headerName, out IEnumerable<string>? values), $"Missing header '{headerName}'.");
        return Assert.Single(values);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return JsonDocument.Parse(body);
    }
}
