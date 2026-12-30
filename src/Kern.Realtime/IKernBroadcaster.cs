namespace Kern.Realtime;

public interface IKernBroadcaster
{
    Task BroadcastAsync(
        string channel,
        string eventName,
        object? payload = null,
        CancellationToken cancellationToken = default);

    Task InvalidateAsync(
        string channel,
        CancellationToken cancellationToken = default);
}
