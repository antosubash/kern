using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using Kern.Auth;
using Kern.Data.Testing;
using Kern.Realtime;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class AuthRealtimeRevocationTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly Uri _hubUri = new("http://localhost/_kern/realtime");
    private static readonly TimeSpan _eventTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _revokeTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ControlChannel_RemainsFailClosedForBroadcastAndSubscribe()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartInMemoryAppAsync(cancellationToken);

        IKernBroadcaster broadcaster = app.Services.GetRequiredService<IKernBroadcaster>();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            broadcaster.BroadcastAsync(
                "_kern:control",
                "revoke:session",
                new { sessionId = "fake-session" },
                cancellationToken));

        await using HubConnection connection = CreateHubConnection(app);
        await connection.StartAsync(cancellationToken);

        await Assert.ThrowsAsync<HubException>(() =>
            connection.InvokeAsync("Subscribe", "_kern:control", cancellationToken));

        await connection.StopAsync(cancellationToken);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task CookieAuth_EnforcesRule16ExpiredLoginAndAccessDeniedResponses()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const string userId = "alice-user-42";
        Guid preExistingSessionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        string preExistingSid = preExistingSessionId.ToString("D", CultureInfo.InvariantCulture);

        await using WebApplication app = await StartRule16AppAsync(userId, preExistingSid, cancellationToken);
        HttpClient client = app.GetTestServer().CreateClient();

        using (HttpResponseMessage apiUnauth = await client.GetAsync(
            new Uri("/api/protected", UriKind.Relative),
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, apiUnauth.StatusCode);
        }

        using (HttpRequestMessage inertiaUnauthRequest = CreateGetRequest("/protected", inertia: true))
        using (HttpResponseMessage inertiaUnauth = await client.SendAsync(inertiaUnauthRequest, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.Conflict, inertiaUnauth.StatusCode);
            Assert.True(inertiaUnauth.Headers.TryGetValues(
                KernAuthDefaults.InertiaLocationHeader,
                out IEnumerable<string>? locationValues));
            Assert.Equal("/login?expired=1", Assert.Single(locationValues));
        }

        using (HttpResponseMessage htmlUnauth = await client.GetAsync(
            new Uri("/protected?tab=2", UriKind.Relative),
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.Found, htmlUnauth.StatusCode);
            Assert.Equal(
                "/login?returnUrl=%2Fprotected%3Ftab%3D2",
                htmlUnauth.Headers.Location?.OriginalString);
        }

        string cookieHeader;
        Guid issuedSessionId;
        using (HttpResponseMessage signInResponse = await client.PostAsync(
            new Uri("/signin", UriKind.Relative),
            content: null,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, signInResponse.StatusCode);
            using JsonDocument doc = await ReadJsonAsync(signInResponse, cancellationToken);
            issuedSessionId = doc.RootElement.GetProperty("sessionId").GetGuid();

            Assert.NotEqual(Guid.Empty, issuedSessionId);
            Assert.NotEqual(preExistingSessionId, issuedSessionId);

            string setCookieHeader;
            (cookieHeader, setCookieHeader) = ExtractSessionCookie(signInResponse);

            Assert.Contains("httponly", setCookieHeader, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", setCookieHeader, StringComparison.OrdinalIgnoreCase);

            int equalsIndex = cookieHeader.IndexOf('=', StringComparison.Ordinal);
            string cookieValue = cookieHeader[(equalsIndex + 1)..];
            Assert.DoesNotContain(userId, cookieValue, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(
                issuedSessionId.ToString("D", CultureInfo.InvariantCulture),
                cookieValue,
                StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(preExistingSid, cookieValue, StringComparison.OrdinalIgnoreCase);
        }

        using (HttpRequestMessage sidRequest = CreateGetRequest("/api/sid", cookieHeader: cookieHeader))
        using (HttpResponseMessage sidResponse = await client.SendAsync(sidRequest, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, sidResponse.StatusCode);
            string activeSid = await sidResponse.Content.ReadAsStringAsync(cancellationToken);
            Assert.Equal(issuedSessionId.ToString("D", CultureInfo.InvariantCulture), activeSid);
            Assert.NotEqual(preExistingSid, activeSid);
        }

        using (HttpRequestMessage protectedRequest = CreateGetRequest("/api/protected", cookieHeader: cookieHeader))
        using (HttpResponseMessage protectedResponse = await client.SendAsync(protectedRequest, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, protectedResponse.StatusCode);
        }

        using (HttpRequestMessage apiAdminRequest = CreateGetRequest("/api/admin", cookieHeader: cookieHeader))
        using (HttpResponseMessage apiAdminResponse = await client.SendAsync(apiAdminRequest, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.Forbidden, apiAdminResponse.StatusCode);
        }

        using (HttpRequestMessage inertiaAdminRequest = CreateGetRequest(
            "/admin",
            cookieHeader: cookieHeader,
            inertia: true))
        using (HttpResponseMessage inertiaAdminResponse = await client.SendAsync(
            inertiaAdminRequest,
            cancellationToken))
        {
            Assert.Equal(HttpStatusCode.Forbidden, inertiaAdminResponse.StatusCode);
        }

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task MultiNodePostgres_SignOutOnNode1_RevokesCookieAndAbortsSignalROnNode2()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        string postgresChannel = CreatePostgresChannel();
        await using WebApplication node1 = await StartMultiNodeAppAsync(
            database.ConnectionString,
            postgresChannel,
            cancellationToken);
        await using WebApplication node2 = await StartMultiNodeAppAsync(
            database.ConnectionString,
            postgresChannel,
            cancellationToken);

        // Ensure node2's LISTEN loop is active before node1 issues NOTIFY.
        await using IAsyncDisposable readySubscription = await node2.Services
            .GetRequiredService<IRealtimeBackplane>()
            .SubscribeAsync(static (_, _) => ValueTask.CompletedTask, cancellationToken);

        HttpClient node1Client = node1.GetTestServer().CreateClient();
        HttpClient node2Client = node2.GetTestServer().CreateClient();

        string aliceCookie = await SignInAsync(node1Client, "alice", cancellationToken);

        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(node1Client, "/api/me", aliceCookie, cancellationToken));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(node2Client, "/api/me", aliceCookie, cancellationToken));

        await using HubConnection connection = CreateHubConnection(node2, aliceCookie);
        TaskCompletionSource closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closedTcs.TrySetResult();
            return Task.CompletedTask;
        };

        Channel<RealtimeClientEvent> received = CreateEventChannel();
        using IDisposable handler = connection.On<RealtimeClientEvent>(
            KernRealtimeHub.ClientEventMethod,
            evt => received.Writer.TryWrite(evt));

        await connection.StartAsync(cancellationToken);

        await Assert.ThrowsAsync<HubException>(() =>
            connection.InvokeAsync("Subscribe", "users:other-user", cancellationToken));

        await connection.InvokeAsync("Subscribe", "users:alice", cancellationToken);

        IKernBroadcaster node1Broadcaster = node1.Services.GetRequiredService<IKernBroadcaster>();
        await node1Broadcaster.BroadcastAsync("users:alice", "ping", new { ok = true }, cancellationToken);

        RealtimeClientEvent pingEvent = await ReadEventAsync(received.Reader, _eventTimeout, cancellationToken);
        Assert.Equal("users:alice", pingEvent.Channel);
        Assert.Equal("ping", pingEvent.Event);
        Assert.NotNull(pingEvent.Payload);
        Assert.True(pingEvent.Payload.Value.GetProperty("ok").GetBoolean());

        using (HttpRequestMessage signOutRequest = CreatePostRequest("/signout", aliceCookie))
        using (HttpResponseMessage signOutResponse = await node1Client.SendAsync(signOutRequest, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, signOutResponse.StatusCode);
        }

        await closedTcs.Task.WaitAsync(_revokeTimeout, cancellationToken);

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            await GetStatusAsync(node1Client, "/api/me", aliceCookie, cancellationToken));
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            await GetStatusAsync(node2Client, "/api/me", aliceCookie, cancellationToken));

        await node2.StopAsync(cancellationToken);
        await node1.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task MultiNodePostgres_RevokeAllForUser_AbortsAllUserSessionsAndLeavesOtherUsersConnected()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        string postgresChannel = CreatePostgresChannel();
        await using WebApplication node1 = await StartMultiNodeAppAsync(
            database.ConnectionString,
            postgresChannel,
            cancellationToken);
        await using WebApplication node2 = await StartMultiNodeAppAsync(
            database.ConnectionString,
            postgresChannel,
            cancellationToken);

        // Ensure node2's LISTEN loop is active before node1 issues NOTIFY.
        await using IAsyncDisposable readySubscription = await node2.Services
            .GetRequiredService<IRealtimeBackplane>()
            .SubscribeAsync(static (_, _) => ValueTask.CompletedTask, cancellationToken);

        HttpClient node1Client = node1.GetTestServer().CreateClient();
        HttpClient node2Client = node2.GetTestServer().CreateClient();

        string aliceCookie = await SignInAsync(node1Client, "alice", cancellationToken);
        string bobCookie = await SignInAsync(node1Client, "bob", cancellationToken);

        await using HubConnection aliceConnection = CreateHubConnection(node2, aliceCookie);
        TaskCompletionSource aliceClosedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        aliceConnection.Closed += _ =>
        {
            aliceClosedTcs.TrySetResult();
            return Task.CompletedTask;
        };

        await using HubConnection bobConnection = CreateHubConnection(node2, bobCookie);
        Channel<RealtimeClientEvent> bobReceived = CreateEventChannel();
        using IDisposable bobHandler = bobConnection.On<RealtimeClientEvent>(
            KernRealtimeHub.ClientEventMethod,
            evt => bobReceived.Writer.TryWrite(evt));

        await aliceConnection.StartAsync(cancellationToken);
        await aliceConnection.InvokeAsync("Subscribe", "users:alice", cancellationToken);

        await bobConnection.StartAsync(cancellationToken);
        await bobConnection.InvokeAsync("Subscribe", "users:bob", cancellationToken);

        IKernSessionManager node1Sessions = node1.Services.GetRequiredService<IKernSessionManager>();
        int revokedCount = await node1Sessions.RevokeAllForUserAsync("alice", cancellationToken);
        Assert.Equal(1, revokedCount);

        await aliceClosedTcs.Task.WaitAsync(_revokeTimeout, cancellationToken);

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            await GetStatusAsync(node1Client, "/api/me", aliceCookie, cancellationToken));
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            await GetStatusAsync(node2Client, "/api/me", aliceCookie, cancellationToken));
        Assert.Equal(
            HttpStatusCode.OK,
            await GetStatusAsync(node1Client, "/api/me", bobCookie, cancellationToken));
        Assert.Equal(
            HttpStatusCode.OK,
            await GetStatusAsync(node2Client, "/api/me", bobCookie, cancellationToken));

        IKernBroadcaster node1Broadcaster = node1.Services.GetRequiredService<IKernBroadcaster>();
        await node1Broadcaster.BroadcastAsync("users:bob", "still-alive", new { user = "bob" }, cancellationToken);

        RealtimeClientEvent bobEvent = await ReadEventAsync(bobReceived.Reader, _eventTimeout, cancellationToken);
        Assert.Equal("users:bob", bobEvent.Channel);
        Assert.Equal("still-alive", bobEvent.Event);
        Assert.NotNull(bobEvent.Payload);
        Assert.Equal("bob", bobEvent.Payload.Value.GetProperty("user").GetString());

        await bobConnection.StopAsync(cancellationToken);
        await node2.StopAsync(cancellationToken);
        await node1.StopAsync(cancellationToken);
    }

    private static async Task<WebApplication> StartInMemoryAppAsync(CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddKernAuth();
        builder.Services.AddKernRealtime(static options => options.AddPublicChannel("tasks"));

        WebApplication app = builder.Build();
        app.UseKernAuth();
        app.MapKernRealtime();

        await app.StartAsync(cancellationToken);
        return app;
    }

    private static async Task<WebApplication> StartRule16AppAsync(
        string userId,
        string preExistingSid,
        CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddKernAuth();
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("AdminOnly", static policy => policy.RequireRole("admin"));

        WebApplication app = builder.Build();
        app.UseKernAuth();

        app.MapPost("/signin", async (HttpContext httpContext, IKernSessionManager sessionManager) =>
        {
            ClaimsIdentity identity = new(
                [
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim(ClaimTypes.Role, "member"),
                    new Claim(KernAuthDefaults.SessionIdClaimType, preExistingSid),
                ],
                KernAuthDefaults.AuthenticationScheme);

            Guid sessionId = await sessionManager.SignInAsync(
                httpContext,
                new ClaimsPrincipal(identity),
                cancellationToken: httpContext.RequestAborted);

            return Results.Ok(new { sessionId });
        });

        app.MapGet("/api/protected", static (HttpContext httpContext) =>
                Results.Ok(new { user = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) }))
            .RequireAuthorization();

        app.MapGet("/api/sid", static (HttpContext httpContext) =>
                Results.Text(httpContext.User.FindFirstValue(KernAuthDefaults.SessionIdClaimType) ?? string.Empty))
            .RequireAuthorization();

        app.MapGet("/protected", static () => Results.Text("ok"))
            .RequireAuthorization();

        app.MapGet("/api/admin", static () => Results.Text("admin"))
            .RequireAuthorization("AdminOnly");

        app.MapGet("/admin", static () => Results.Text("admin"))
            .RequireAuthorization("AdminOnly");

        await app.StartAsync(cancellationToken);
        return app;
    }

    private static async Task<WebApplication> StartMultiNodeAppAsync(
        string connectionString,
        string postgresChannel,
        CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.Services.AddKernAuth(options =>
        {
            options.PostgresConnectionString = connectionString;
            options.ApplicationName = "RevokeTest";
        });

        builder.Services.AddKernRealtime(options =>
        {
            options.PostgresConnectionString = connectionString;
            options.PostgresChannel = postgresChannel;
            options.AddChannel(
                "users:{userId}",
                authorizeAsync: static (ctx, _) => ValueTask.FromResult(
                    string.Equals(
                        ctx.User.FindFirstValue(ClaimTypes.NameIdentifier),
                        ctx.Parameters["userId"],
                        StringComparison.Ordinal)));
        });

        WebApplication app = builder.Build();
        app.UseKernAuth();
        app.MapKernRealtime();

        app.MapPost("/signin/{userId}", async (
            string userId,
            HttpContext httpContext,
            IKernSessionManager sessionManager) =>
        {
            ClaimsIdentity identity = new(
                [new Claim(ClaimTypes.NameIdentifier, userId)],
                KernAuthDefaults.AuthenticationScheme);

            Guid sessionId = await sessionManager.SignInAsync(
                httpContext,
                new ClaimsPrincipal(identity),
                cancellationToken: httpContext.RequestAborted);

            return Results.Ok(new { sessionId });
        });

        app.MapPost("/signout", async (HttpContext httpContext, IKernSessionManager sessionManager) =>
        {
            await sessionManager.SignOutAsync(httpContext, httpContext.RequestAborted);
            return Results.Ok();
        });

        app.MapGet("/api/me", static (HttpContext httpContext) =>
                Results.Ok(new { user = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) }))
            .RequireAuthorization();

        await app.StartAsync(cancellationToken);
        return app;
    }

    private static async Task<string> SignInAsync(
        HttpClient client,
        string userId,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.PostAsync(
            new Uri($"/signin/{Uri.EscapeDataString(userId)}", UriKind.Relative),
            content: null,
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        (string cookieHeader, _) = ExtractSessionCookie(response);
        return cookieHeader;
    }

    private static async Task<HttpStatusCode> GetStatusAsync(
        HttpClient client,
        string path,
        string cookieHeader,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = CreateGetRequest(path, cookieHeader: cookieHeader);
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        return response.StatusCode;
    }

    private static (string CookieHeader, string SetCookieHeader) ExtractSessionCookie(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values));
        string prefix = $"{KernAuthDefaults.DefaultCookieName}=";
        string setCookie = Assert.Single(values, header => header.StartsWith(prefix, StringComparison.Ordinal));
        int separatorIndex = setCookie.IndexOf(';', StringComparison.Ordinal);
        string cookieHeader = separatorIndex >= 0 ? setCookie[..separatorIndex] : setCookie;
        return (cookieHeader, setCookie);
    }

    private static HttpRequestMessage CreateGetRequest(
        string path,
        string? cookieHeader = null,
        bool inertia = false)
    {
        HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        if (cookieHeader is not null)
        {
            request.Headers.Add("Cookie", cookieHeader);
        }

        if (inertia)
        {
            request.Headers.Add(KernAuthDefaults.InertiaHeader, "true");
        }

        return request;
    }

    private static HttpRequestMessage CreatePostRequest(string path, string cookieHeader)
    {
        HttpRequestMessage request = new(HttpMethod.Post, new Uri(path, UriKind.Relative));
        request.Headers.Add("Cookie", cookieHeader);
        return request;
    }

    private static HubConnection CreateHubConnection(WebApplication app, string? cookieHeader = null) =>
        new HubConnectionBuilder()
            .WithUrl(_hubUri, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => app.GetTestServer().CreateHandler();
                if (cookieHeader is not null)
                {
                    options.Headers.Add("Cookie", cookieHeader);
                }
            })
            .Build();

    private static Channel<RealtimeClientEvent> CreateEventChannel() =>
        Channel.CreateUnbounded<RealtimeClientEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

    private static async Task<RealtimeClientEvent> ReadEventAsync(
        ChannelReader<RealtimeClientEvent> reader,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        return await reader.ReadAsync(timeoutCts.Token);
    }

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonDocument.Parse(body);
    }

    private static string CreatePostgresChannel() => $"kern_rt_auth_{Guid.NewGuid():N}"[..24];

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
