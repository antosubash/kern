using System.Text.Json;

namespace Kern.Realtime;

public sealed class KernRealtimeRevoker : IKernRealtimeRevoker
{
    private readonly IRealtimeBackplane _backplane;
    private readonly TimeProvider _timeProvider;
    private readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public KernRealtimeRevoker(IRealtimeBackplane backplane, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(backplane);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _backplane = backplane;
        _timeProvider = timeProvider;
    }

    public Task RevokeSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        string payloadJson = JsonSerializer.Serialize(new { sessionId }, _serializerOptions);
        RealtimeMessage message = new(
            KernRealtimeControl.ControlChannel,
            KernRealtimeControl.RevokeSessionEvent,
            payloadJson,
            _timeProvider.GetUtcNow());
        return _backplane.PublishAsync(message, cancellationToken);
    }

    public Task RevokeUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        string payloadJson = JsonSerializer.Serialize(new { userId }, _serializerOptions);
        RealtimeMessage message = new(
            KernRealtimeControl.ControlChannel,
            KernRealtimeControl.RevokeUserEvent,
            payloadJson,
            _timeProvider.GetUtcNow());
        return _backplane.PublishAsync(message, cancellationToken);
    }
}
