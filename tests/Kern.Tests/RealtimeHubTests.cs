using System.Security.Claims;
using System.Threading.Channels;
using Kern.Data.Testing;
using Kern.Realtime;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class RealtimeHubTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly Uri _hubUri = new("http://localhost/_kern/realtime");
    private static readonly TimeSpan _eventTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task PublicChannel_Subscribe_ReceivesInvalidateAndBroadcast()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartNodeAsync(
            static options => options.AddPublicChannel("tasks"),
            cancellationToken);

        await using HubConnection connection = CreateHubConnection(app);
        Channel<RealtimeClientEvent> received = CreateEventChannel();
        using IDisposable handler = connection.On<RealtimeClientEvent>(
            KernRealtimeHub.ClientEventMethod,
            evt => received.Writer.TryWrite(evt));

        await connection.StartAsync(cancellationToken);
        await connection.InvokeAsync("Subscribe", "tasks", cancellationToken);

        IKernBroadcaster broadcaster = app.Services.GetRequiredService<IKernBroadcaster>();
        await broadcaster.InvalidateAsync("tasks", cancellationToken);
        await broadcaster.BroadcastAsync("tasks", "created", new { id = 7 }, cancellationToken);

        RealtimeClientEvent invalidated = await ReadEventAsync(received.Reader, _eventTimeout, cancellationToken);
        RealtimeClientEvent created = await ReadEventAsync(received.Reader, _eventTimeout, cancellationToken);

        Assert.Equal("tasks", invalidated.Channel);
        Assert.Equal("invalidate", invalidated.Event);
        Assert.Null(invalidated.Payload);

        Assert.Equal("tasks", created.Channel);
        Assert.Equal("created", created.Event);
        Assert.NotNull(created.Payload);
        Assert.Equal(7, created.Payload.Value.GetProperty("id").GetInt32());

        await connection.StopAsync(cancellationToken);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task UnregisteredAndInvalidChannels_FailWithHubException()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartNodeAsync(
            static options => options.AddPublicChannel("tasks"),
            cancellationToken);

        await using HubConnection connection = CreateHubConnection(app);
        await connection.StartAsync(cancellationToken);

        await Assert.ThrowsAsync<HubException>(
            () => connection.InvokeAsync("Subscribe", "unknown.channel", cancellationToken));
        await Assert.ThrowsAsync<HubException>(
            () => connection.InvokeAsync("Subscribe", "Bad Channel!", cancellationToken));
        await Assert.ThrowsAsync<HubException>(
            () => connection.InvokeAsync("Subscribe", "tasks::1", cancellationToken));
        await Assert.ThrowsAsync<HubException>(
            () => connection.InvokeAsync("Unsubscribe", "Bad Channel!", cancellationToken));

        await connection.StopAsync(cancellationToken);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task AuthorizedChannel_EnforcesCustomAuthorizerAndDefaultAuthentication()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartNodeAsync(
            static options =>
            {
                options.AddChannel("private.feed");
                options.AddChannel(
                    "workflows:{runId}",
                    authorizeAsync: static (ctx, _) => ValueTask.FromResult(
                        string.Equals(ctx.Parameters["runId"], "allowed-1", StringComparison.Ordinal)
                        && ctx.User.IsInRole("approver")));
            },
            cancellationToken,
            enableTestAuth: true);

        await using (HubConnection anonymous = CreateHubConnection(app))
        {
            await anonymous.StartAsync(cancellationToken);
            await Assert.ThrowsAsync<HubException>(
                () => anonymous.InvokeAsync("Subscribe", "private.feed", cancellationToken));
            await anonymous.StopAsync(cancellationToken);
        }

        await using (HubConnection member = CreateHubConnection(
            app,
            static headers => headers["X-Test-User"] = "alice"))
        {
            await member.StartAsync(cancellationToken);
            await Assert.ThrowsAsync<HubException>(
                () => member.InvokeAsync("Subscribe", "workflows:allowed-1", cancellationToken));
            await member.StopAsync(cancellationToken);
        }

        await using (HubConnection approver = CreateHubConnection(
            app,
            static headers =>
            {
                headers["X-Test-User"] = "bob";
                headers["X-Test-Role"] = "approver";
            }))
        {
            await approver.StartAsync(cancellationToken);
            await approver.InvokeAsync("Subscribe", "private.feed", cancellationToken);
            await approver.InvokeAsync("Subscribe", "workflows:allowed-1", cancellationToken);
            await Assert.ThrowsAsync<HubException>(
                () => approver.InvokeAsync("Subscribe", "workflows:other-2", cancellationToken));
            await approver.StopAsync(cancellationToken);
        }

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Unsubscribe_StopsSubsequentDeliveries()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = await StartNodeAsync(
            static options =>
            {
                options.AddPublicChannel("tasks");
                options.AddPublicChannel("other");
            },
            cancellationToken);

        await using HubConnection connection = CreateHubConnection(app);
        Channel<RealtimeClientEvent> received = CreateEventChannel();
        using IDisposable handler = connection.On<RealtimeClientEvent>(
            KernRealtimeHub.ClientEventMethod,
            evt => received.Writer.TryWrite(evt));

        await connection.StartAsync(cancellationToken);
        await connection.InvokeAsync("Subscribe", "tasks", cancellationToken);
        await connection.InvokeAsync("Subscribe", "other", cancellationToken);

        IKernBroadcaster broadcaster = app.Services.GetRequiredService<IKernBroadcaster>();
        await broadcaster.BroadcastAsync("tasks", "updated", new { seq = 1 }, cancellationToken);

        RealtimeClientEvent first = await ReadEventAsync(received.Reader, _eventTimeout, cancellationToken);
        Assert.Equal("tasks", first.Channel);
        Assert.Equal("updated", first.Event);
        Assert.NotNull(first.Payload);
        Assert.Equal(1, first.Payload.Value.GetProperty("seq").GetInt32());

        await connection.InvokeAsync("Unsubscribe", "tasks", cancellationToken);

        // Broadcast on the unsubscribed channel before a probe on "other" so ordered delivery flushes any leak.
        await broadcaster.BroadcastAsync("tasks", "updated", new { seq = 2 }, cancellationToken);
        await broadcaster.BroadcastAsync("other", "sync", new { seq = 3 }, cancellationToken);

        RealtimeClientEvent probe = await ReadEventAsync(received.Reader, _eventTimeout, cancellationToken);
        Assert.Equal("other", probe.Channel);
        Assert.Equal("sync", probe.Event);
        Assert.NotNull(probe.Payload);
        Assert.Equal(3, probe.Payload.Value.GetProperty("seq").GetInt32());
        Assert.False(received.Reader.TryRead(out _));

        await connection.StopAsync(cancellationToken);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task TwoNodePostgres_BroadcastOnNodeB_ReachesSignalRClientOnNodeA()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        string connectionString = database.ConnectionString;
        await using WebApplication nodeA = await StartNodeAsync(
            options =>
            {
                options.PostgresConnectionString = connectionString;
                options.AddPublicChannel("tasks");
            },
            cancellationToken);
        await using WebApplication nodeB = await StartNodeAsync(
            options =>
            {
                options.PostgresConnectionString = connectionString;
                options.AddPublicChannel("tasks");
            },
            cancellationToken);

        // Ensure nodeA's LISTEN loop is active before nodeB issues NOTIFY.
        await using IAsyncDisposable readySubscription = await nodeA.Services
            .GetRequiredService<IRealtimeBackplane>()
            .SubscribeAsync(static (_, _) => ValueTask.CompletedTask, cancellationToken);

        await using HubConnection connection = CreateHubConnection(nodeA);
        Channel<RealtimeClientEvent> received = CreateEventChannel();
        using IDisposable handler = connection.On<RealtimeClientEvent>(
            KernRealtimeHub.ClientEventMethod,
            evt => received.Writer.TryWrite(evt));

        await connection.StartAsync(cancellationToken);
        await connection.InvokeAsync("Subscribe", "tasks", cancellationToken);

        IKernBroadcaster nodeBBroadcaster = nodeB.Services.GetRequiredService<IKernBroadcaster>();
        await nodeBBroadcaster.InvalidateAsync("tasks", cancellationToken);

        RealtimeClientEvent invalidated = await ReadEventAsync(received.Reader, _eventTimeout, cancellationToken);
        Assert.Equal("tasks", invalidated.Channel);
        Assert.Equal("invalidate", invalidated.Event);
        Assert.Null(invalidated.Payload);

        await connection.StopAsync(cancellationToken);
        await nodeB.StopAsync(cancellationToken);
        await nodeA.StopAsync(cancellationToken);
    }

    private static async Task<WebApplication> StartNodeAsync(
        Action<KernRealtimeOptions> configureRealtime,
        CancellationToken cancellationToken,
        bool enableTestAuth = false)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddKernRealtime(configureRealtime);

        WebApplication app = builder.Build();

        if (enableTestAuth)
        {
            app.Use(async (context, next) =>
            {
                string user = context.Request.Headers["X-Test-User"].ToString();
                if (!string.IsNullOrWhiteSpace(user))
                {
                    List<Claim> claims = [new(ClaimTypes.Name, user)];
                    string role = context.Request.Headers["X-Test-Role"].ToString();
                    if (!string.IsNullOrWhiteSpace(role))
                    {
                        claims.Add(new Claim(ClaimTypes.Role, role));
                    }

                    ClaimsIdentity identity = new(claims, authenticationType: "test");
                    context.User = new ClaimsPrincipal(identity);
                }

                await next(context);
            });
        }

        app.MapKernRealtime();
        await app.StartAsync(cancellationToken);
        return app;
    }

    private static HubConnection CreateHubConnection(
        WebApplication app,
        Action<IDictionary<string, string>>? configureHeaders = null) =>
        new HubConnectionBuilder()
            .WithUrl(_hubUri, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => app.GetTestServer().CreateHandler();
                configureHeaders?.Invoke(options.Headers);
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

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
