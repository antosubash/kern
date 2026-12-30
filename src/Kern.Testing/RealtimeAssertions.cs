using Kern.Realtime;
using Kern.Realtime.Drivers;

namespace Kern.Testing;

/// <summary>
/// Scoped assertions over realtime messages broadcast through a <see cref="KernTestApp{TEntryPoint}"/> instance.
/// </summary>
public sealed class KernRealtimeAssertions
{
    private readonly FakeRealtimeState _state;

    internal KernRealtimeAssertions(FakeRealtimeState state)
    {
        _state = state;
    }

    public IReadOnlyList<RealtimeMessage> Messages => _state.GetMessages();

    public RealtimeMessage AssertBroadcast(string channel, string? eventName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        if (eventName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        }

        IReadOnlyList<RealtimeMessage> snapshot = _state.GetMessages();
        RealtimeMessage? match = snapshot.FirstOrDefault(message =>
            string.Equals(message.Channel, channel, StringComparison.Ordinal)
            && (eventName is null || string.Equals(message.Event, eventName, StringComparison.Ordinal)));

        if (match is null)
        {
            string eventDetail = eventName is null ? string.Empty : $" and event '{eventName}'";
            throw new KernAssertionException(
                $"Expected a realtime broadcast on channel '{channel}'{eventDetail}, but no matching message was found ({snapshot.Count} recorded).");
        }

        return match;
    }

    public RealtimeMessage AssertInvalidated(string channel) =>
        AssertBroadcast(channel, "invalidate");

    public void AssertNothingBroadcast()
    {
        IReadOnlyList<RealtimeMessage> snapshot = _state.GetMessages();
        if (snapshot.Count > 0)
        {
            throw new KernAssertionException(
                $"Expected no realtime messages to be broadcast, but {snapshot.Count} message(s) were recorded.");
        }
    }

    public void Clear() => _state.Clear();
}

internal sealed class FakeRealtimeState
{
    private readonly Lock _gate = new();
    private readonly List<RealtimeMessage> _messages = [];

    public IReadOnlyList<RealtimeMessage> GetMessages()
    {
        lock (_gate)
        {
            return [.. _messages];
        }
    }

    public void Record(RealtimeMessage message)
    {
        lock (_gate)
        {
            _messages.Add(message);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _messages.Clear();
        }
    }
}

internal sealed class RecordingRealtimeBackplane(
    InMemoryRealtimeBackplane inner,
    FakeRealtimeState state) : IRealtimeBackplane, IAsyncDisposable
{
    public async Task PublishAsync(RealtimeMessage message, CancellationToken cancellationToken = default)
    {
        await inner.PublishAsync(message, cancellationToken);
        state.Record(message);
    }

    public Task<IAsyncDisposable> SubscribeAsync(
        Func<RealtimeMessage, CancellationToken, ValueTask> handler,
        CancellationToken cancellationToken = default) =>
        inner.SubscribeAsync(handler, cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
