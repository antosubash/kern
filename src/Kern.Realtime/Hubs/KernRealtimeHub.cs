using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace Kern.Realtime.Hubs;

public sealed class KernRealtimeHub : Hub
{
    public const string ClientEventMethod = "kern:event";

    private readonly KernChannelRegistry _registry;
    private readonly KernRealtimeConnectionTracker _connectionTracker;
    private readonly IServiceProvider _services;
    private readonly ILogger<KernRealtimeHub> _logger;

    public KernRealtimeHub(
        KernChannelRegistry registry,
        KernRealtimeConnectionTracker connectionTracker,
        IServiceProvider services,
        ILogger<KernRealtimeHub> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(connectionTracker);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);

        _registry = registry;
        _connectionTracker = connectionTracker;
        _services = services;
        _logger = logger;
    }

    public override Task OnConnectedAsync()
    {
        if (Context.User?.Identity?.IsAuthenticated == true)
        {
            string? userId = Context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            string? sessionId = Context.User.FindFirstValue(KernRealtimeControl.SessionIdClaimType);
            _connectionTracker.Track(Context, userId, sessionId);
        }

        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _connectionTracker.Untrack(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    public async Task Subscribe(string channel)
    {
        if (!KernRealtimeValidator.IsValidChannelName(channel))
        {
            throw new HubException("Invalid realtime channel name.");
        }

        if (!_registry.TryMatch(channel, out KernChannelRegistration? registration, out IReadOnlyDictionary<string, string> parameters))
        {
            throw new HubException("Realtime channel is not registered.");
        }

        bool allowed;
        if (registration.AllowAnonymous)
        {
            allowed = true;
        }
        else if (registration.AuthorizeAsync is not null)
        {
            KernChannelContext context = new(
                channel,
                Context.User ?? new ClaimsPrincipal(),
                Context.ConnectionId,
                parameters,
                _services);
            allowed = await registration.AuthorizeAsync(context, Context.ConnectionAborted);
        }
        else
        {
            allowed = Context.User?.Identity?.IsAuthenticated == true;
        }

        if (!allowed)
        {
            _logger.LogWarning(
                "Unauthorized realtime subscription denied for channel {Channel} on connection {ConnectionId}.",
                channel,
                Context.ConnectionId);
            throw new HubException("Unauthorized to subscribe to this realtime channel.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, channel, Context.ConnectionAborted);
    }

    public async Task Unsubscribe(string channel)
    {
        if (!KernRealtimeValidator.IsValidChannelName(channel))
        {
            throw new HubException("Invalid realtime channel name.");
        }

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, channel, Context.ConnectionAborted);
    }
}
