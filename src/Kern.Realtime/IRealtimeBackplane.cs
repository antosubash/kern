namespace Kern.Realtime;

public interface IRealtimeBackplane
{
    Task PublishAsync(RealtimeMessage message, CancellationToken cancellationToken = default);

    Task<IAsyncDisposable> SubscribeAsync(
        Func<RealtimeMessage, CancellationToken, ValueTask> handler,
        CancellationToken cancellationToken = default);
}
