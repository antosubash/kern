using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace Kern.Realtime.Hubs;

public sealed class KernRealtimeConnectionTracker
{
    private readonly ConcurrentDictionary<string, TrackedConnection> _connections = new(StringComparer.Ordinal);

    public void Track(HubCallerContext context, string? userId, string? sessionId)
    {
        ArgumentNullException.ThrowIfNull(context);
        _connections[context.ConnectionId] = new TrackedConnection(context, userId, sessionId);
    }

    public void Untrack(string connectionId)
    {
        if (!string.IsNullOrEmpty(connectionId))
        {
            _connections.TryRemove(connectionId, out _);
        }
    }

    public int AbortSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        int aborted = 0;
        foreach (KeyValuePair<string, TrackedConnection> entry in _connections)
        {
            if (string.Equals(entry.Value.SessionId, sessionId, StringComparison.Ordinal))
            {
                if (_connections.TryRemove(entry.Key, out TrackedConnection? removed))
                {
                    AbortSafely(removed.Context);
                    aborted++;
                }
            }
        }

        return aborted;
    }

    public int AbortUser(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        int aborted = 0;
        foreach (KeyValuePair<string, TrackedConnection> entry in _connections)
        {
            if (string.Equals(entry.Value.UserId, userId, StringComparison.Ordinal))
            {
                if (_connections.TryRemove(entry.Key, out TrackedConnection? removed))
                {
                    AbortSafely(removed.Context);
                    aborted++;
                }
            }
        }

        return aborted;
    }

    private static void AbortSafely(HubCallerContext context)
    {
        try
        {
            context.Abort();
        }
        catch (ObjectDisposedException)
        {
            // Connection already closed concurrently.
        }
    }

    private sealed record TrackedConnection(HubCallerContext Context, string? UserId, string? SessionId);
}
