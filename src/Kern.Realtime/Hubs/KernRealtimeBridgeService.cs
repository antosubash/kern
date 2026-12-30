using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kern.Realtime.Hubs;

internal sealed class KernRealtimeBridgeService : BackgroundService
{
    private readonly IRealtimeBackplane _backplane;
    private readonly IHubContext<KernRealtimeHub> _hubContext;
    private readonly ILogger<KernRealtimeBridgeService> _logger;

    public KernRealtimeBridgeService(
        IRealtimeBackplane backplane,
        IHubContext<KernRealtimeHub> hubContext,
        ILogger<KernRealtimeBridgeService> logger)
    {
        ArgumentNullException.ThrowIfNull(backplane);
        ArgumentNullException.ThrowIfNull(hubContext);
        ArgumentNullException.ThrowIfNull(logger);

        _backplane = backplane;
        _hubContext = hubContext;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using IAsyncDisposable subscription = await _backplane.SubscribeAsync(ForwardAsync, stoppingToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }

    private async ValueTask ForwardAsync(RealtimeMessage message, CancellationToken cancellationToken)
    {
        JsonElement? payload = null;
        if (message.PayloadJson is not null)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(message.PayloadJson);
                payload = document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Dropped realtime event {Event} on channel {Channel} due to invalid payload JSON.",
                    message.Event,
                    message.Channel);
                return;
            }
        }

        RealtimeClientEvent clientEvent = new(message.Channel, message.Event, payload, message.SentAt);

        try
        {
            await _hubContext.Clients
                .Group(message.Channel)
                .SendAsync(KernRealtimeHub.ClientEventMethod, clientEvent, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown during broadcast.
        }
#pragma warning disable CA1031 // Isolate delivery errors so subsequent backplane messages keep forwarding.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogWarning(
                ex,
                "Failed to forward realtime event {Event} on channel {Channel}.",
                message.Event,
                message.Channel);
        }
    }
}
