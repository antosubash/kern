namespace Kern.Realtime;

public interface IKernRealtimeRevoker
{
    Task RevokeSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    Task RevokeUserAsync(string userId, CancellationToken cancellationToken = default);
}
