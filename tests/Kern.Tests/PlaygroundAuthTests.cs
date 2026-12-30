using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Kern.Tests;

public sealed class PlaygroundAuthTests
{
    private const string _inertiaHeader = "X-Inertia";
    private const string _inertiaLocationHeader = "X-Inertia-Location";
    private static readonly Uri _hubUri = new("http://localhost/_kern/realtime");
    private static readonly TimeSpan _disconnectTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task UnauthenticatedRequests_EnforceRule16Responses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        using HttpResponseMessage apiResponse = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, apiResponse.StatusCode);

        using HttpRequestMessage inertiaRequest = new(HttpMethod.Get, new Uri("/account", UriKind.Relative));
        inertiaRequest.Headers.Add(_inertiaHeader, "true");
        using HttpResponseMessage inertiaResponse = await client.SendAsync(inertiaRequest, ct);
        Assert.Equal(HttpStatusCode.Conflict, inertiaResponse.StatusCode);
        Assert.Equal("/login?expired=1", inertiaResponse.Headers.GetValues(_inertiaLocationHeader).Single());

        using HttpResponseMessage htmlResponse = await client.GetAsync(new Uri("/account", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Redirect, htmlResponse.StatusCode);
        Assert.Equal("/login?returnUrl=%2Faccount", htmlResponse.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("https://evil.example/steal")]
    [InlineData("//evil.example/steal")]
    [InlineData("/\\evil.example/steal")]
    public async Task FormLogin_SanitizesUnsafeReturnUrl(string unsafeReturnPath)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/login", UriKind.Relative),
            new { email = "demo@kern.dev", password = GetDemoPassword(), returnUrl = unsafeReturnPath },
            ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/account", response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"email":"not-an-email","password":"secret"}""")]
    [InlineData("""{"email":"demo@kern.dev","password":""}""")]
    [InlineData("""{"email":"demo@kern.dev","password":"secret","extra":true}""")]
    public async Task ApiLogin_RejectsInvalidPayloads(string json)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        using StringContent content = new(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            content,
            ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Login_WrongPassword_Returns401ForApiAnd422ForForm()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        using HttpResponseMessage apiResponse = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email = "demo@kern.dev", password = "wrong-password" },
            ct);
        Assert.Equal(HttpStatusCode.Unauthorized, apiResponse.StatusCode);

        using HttpResponseMessage formResponse = await client.PostAsJsonAsync(
            new Uri("/login", UriKind.Relative),
            new { email = "demo@kern.dev", password = "wrong-password" },
            ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, formResponse.StatusCode);
    }

    [Fact]
    public async Task LoginAccountPrivateChannelAndLogout_EndSessionAndSignalRConnection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        (string cookieHeader, Guid sessionId) = await SignInAsync(client, "demo@kern.dev", ct);
        Assert.NotEqual(Guid.Empty, sessionId);

        using (HttpRequestMessage homeRequest = new(HttpMethod.Get, new Uri("/", UriKind.Relative)))
        {
            homeRequest.Headers.Add(_inertiaHeader, "true");
            homeRequest.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage homeResponse = await client.SendAsync(homeRequest, ct);
            Assert.Equal(HttpStatusCode.OK, homeResponse.StatusCode);
            using JsonDocument homeDoc = await ReadJsonAsync(homeResponse, ct);
            JsonElement auth = homeDoc.RootElement.GetProperty("props").GetProperty("auth");
            Assert.Equal("demo-user", auth.GetProperty("user").GetProperty("id").GetString());
            Assert.True(auth.GetProperty("can").GetProperty("manageAccount").GetBoolean());
        }

        using (HttpRequestMessage meRequest = new(HttpMethod.Get, new Uri("/api/auth/me", UriKind.Relative)))
        {
            meRequest.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage meResponse = await client.SendAsync(meRequest, ct);
            Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
        }

        using (HttpRequestMessage accountRequest = new(HttpMethod.Get, new Uri("/account", UriKind.Relative)))
        {
            accountRequest.Headers.Add(_inertiaHeader, "true");
            accountRequest.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage accountResponse = await client.SendAsync(accountRequest, ct);
            Assert.Equal(HttpStatusCode.OK, accountResponse.StatusCode);
            using JsonDocument accountDoc = await ReadJsonAsync(accountResponse, ct);
            Assert.Equal("Account", accountDoc.RootElement.GetProperty("component").GetString());
            JsonElement props = accountDoc.RootElement.GetProperty("props");
            Assert.Equal("users:demo-user", props.GetProperty("privateChannel").GetString());
            Assert.Contains(
                props.GetProperty("sessions").EnumerateArray(),
                s => string.Equals(s.GetProperty("sessionId").GetString(), sessionId.ToString("D"), StringComparison.Ordinal) &&
                     s.GetProperty("isCurrent").GetBoolean());
        }

        await using HubConnection connection = new HubConnectionBuilder()
            .WithUrl(_hubUri, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.Headers.Add("Cookie", cookieHeader);
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            })
            .Build();

        TaskCompletionSource closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closedTcs.TrySetResult();
            return Task.CompletedTask;
        };

        await connection.StartAsync(ct);
        await Assert.ThrowsAsync<HubException>(() =>
            connection.InvokeAsync("Subscribe", "users:admin-user", ct));
        await connection.InvokeAsync("Subscribe", "users:demo-user", ct);

        using (HttpRequestMessage logoutRequest = new(HttpMethod.Post, new Uri("/api/auth/logout", UriKind.Relative)))
        {
            logoutRequest.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage logoutResponse = await client.SendAsync(logoutRequest, ct);
            Assert.Equal(HttpStatusCode.OK, logoutResponse.StatusCode);
        }

        await closedTcs.Task.WaitAsync(_disconnectTimeout, ct);

        using HttpRequestMessage afterLogoutRequest = new(HttpMethod.Get, new Uri("/api/auth/me", UriKind.Relative));
        afterLogoutRequest.Headers.Add("Cookie", cookieHeader);
        using HttpResponseMessage afterLogoutResponse = await client.SendAsync(afterLogoutRequest, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogoutResponse.StatusCode);
    }

    [Fact]
    public async Task DeleteSession_PreventsCrossUserIdorRevocation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        (string demoCookie, _) = await SignInAsync(client, "demo@kern.dev", ct);
        (string adminCookie, Guid adminSessionId) = await SignInAsync(client, "admin@kern.dev", ct);

        using (HttpRequestMessage deleteRequest = new(HttpMethod.Delete, new Uri($"/api/auth/sessions/{adminSessionId:D}", UriKind.Relative)))
        {
            deleteRequest.Headers.Add("Cookie", demoCookie);
            using HttpResponseMessage deleteResponse = await client.SendAsync(deleteRequest, ct);
            Assert.Equal(HttpStatusCode.NotFound, deleteResponse.StatusCode);
        }

        using HttpRequestMessage adminMeRequest = new(HttpMethod.Get, new Uri("/api/auth/me", UriKind.Relative));
        adminMeRequest.Headers.Add("Cookie", adminCookie);
        using HttpResponseMessage adminMeResponse = await client.SendAsync(adminMeRequest, ct);
        Assert.Equal(HttpStatusCode.OK, adminMeResponse.StatusCode);
    }

    private static async Task<(string CookieHeader, Guid SessionId)> SignInAsync(
        HttpClient client,
        string email,
        CancellationToken ct)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email, password = GetDemoPassword() },
            ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        string cookieHeader = setCookie.Split(';', 2)[0];

        using JsonDocument doc = await ReadJsonAsync(response, ct);
        Guid sessionId = doc.RootElement.GetProperty("sessionId").GetGuid();
        return (cookieHeader, sessionId);
    }

    private static string GetDemoPassword()
    {
        string? configured = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD");
        return string.IsNullOrWhiteSpace(configured) ? "kern-demo-pass" : configured;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
}
