using System.Diagnostics;
using System.Text.Json;
using Kern.Core.Diagnostics;

namespace Kern.Realtime;

public sealed class KernBroadcaster : IKernBroadcaster
{
    private readonly IRealtimeBackplane _backplane;
    private readonly TimeProvider _timeProvider;
    private readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public KernBroadcaster(IRealtimeBackplane backplane, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(backplane);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _backplane = backplane;
        _timeProvider = timeProvider;
    }

    public async Task BroadcastAsync(
        string channel,
        string eventName,
        object? payload = null,
        CancellationToken cancellationToken = default)
    {
        if (!KernRealtimeValidator.IsValidChannelName(channel))
        {
            throw new ArgumentException($"Invalid realtime channel name '{channel}'.", nameof(channel));
        }

        if (!KernRealtimeValidator.IsValidEventName(eventName))
        {
            throw new ArgumentException($"Invalid realtime event name '{eventName}'.", nameof(eventName));
        }

        string channelPrefix = KernDiagnostics.GetChannelPrefix(channel);
        using Activity? activity = KernDiagnostics.RealtimeSource.StartActivity("kern.realtime.broadcast");
        activity?.SetTag("kern.realtime.channel_prefix", channelPrefix);
        activity?.SetTag("kern.realtime.event", eventName);

        string? payloadJson = payload is null
            ? null
            : JsonSerializer.Serialize(payload, _serializerOptions);

        RealtimeMessage message = new(channel, eventName, payloadJson, _timeProvider.GetUtcNow());
        await _backplane.PublishAsync(message, cancellationToken);

        TagList tags = new()
        {
            { "kern.realtime.channel_prefix", channelPrefix },
            { "kern.realtime.event", eventName },
        };
        KernDiagnostics.RealtimeBroadcasts.Add(1, tags);
    }

    public Task InvalidateAsync(string channel, CancellationToken cancellationToken = default) =>
        BroadcastAsync(channel, "invalidate", payload: null, cancellationToken);
}
