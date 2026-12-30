using System.Threading.Channels;

namespace Kern.Realtime.Drivers;

public sealed class InMemoryRealtimeBackplane : IRealtimeBackplane, IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly int _maxPayloadBytes;
    private readonly List<Subscription> _subscribers = [];
    private bool _disposed;

    public InMemoryRealtimeBackplane()
        : this(new KernRealtimeOptions())
    {
    }

    public InMemoryRealtimeBackplane(KernRealtimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxPayloadBytes);

        _maxPayloadBytes = options.MaxPayloadBytes;
    }

    public Task PublishAsync(RealtimeMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = KernRealtimeValidator.SerializeAndValidate(message, _maxPayloadBytes);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            foreach (Subscription subscriber in _subscribers)
            {
                subscriber.TryWrite(message);
            }
        }

        return Task.CompletedTask;
    }

    public Task<IAsyncDisposable> SubscribeAsync(
        Func<RealtimeMessage, CancellationToken, ValueTask> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        cancellationToken.ThrowIfCancellationRequested();

        Subscription subscription;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            subscription = new(handler, RemoveSubscriber);
            _subscribers.Add(subscription);
        }

        subscription.Start();
        return Task.FromResult<IAsyncDisposable>(subscription);
    }

    public async ValueTask DisposeAsync()
    {
        Subscription[] snapshot;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            snapshot = [.. _subscribers];
            _subscribers.Clear();
        }

        foreach (Subscription subscription in snapshot)
        {
            await subscription.DisposeAsync();
        }
    }

    private void RemoveSubscriber(Subscription subscription)
    {
        lock (_gate)
        {
            _subscribers.Remove(subscription);
        }
    }

    private sealed class Subscription : IAsyncDisposable
    {
        private readonly Func<RealtimeMessage, CancellationToken, ValueTask> _handler;
        private readonly Action<Subscription> _onDispose;
        private readonly Channel<RealtimeMessage> _channel;
        private readonly CancellationTokenSource _cts = new();
        private Task _drainTask = Task.CompletedTask;
        private int _disposed;

        public Subscription(
            Func<RealtimeMessage, CancellationToken, ValueTask> handler,
            Action<Subscription> onDispose)
        {
            _handler = handler;
            _onDispose = onDispose;
            _channel = Channel.CreateUnbounded<RealtimeMessage>(new UnboundedChannelOptions
            {
                SingleReader = true
            });
        }

        public void Start() => _drainTask = DrainAsync();

        public void TryWrite(RealtimeMessage message) => _channel.Writer.TryWrite(message);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _onDispose(this);
            _channel.Writer.TryComplete();
            await _cts.CancelAsync();
            await _drainTask;
            _cts.Dispose();
        }

        private async Task DrainAsync()
        {
            try
            {
                await foreach (RealtimeMessage message in _channel.Reader.ReadAllAsync(_cts.Token))
                {
                    try
                    {
                        await _handler(message, _cts.Token);
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        return;
                    }
#pragma warning disable CA1031 // Isolate subscriber exceptions so sibling subscribers keep receiving messages.
                    catch (Exception)
#pragma warning restore CA1031
                    {
                        // Subscriber failures must not stop message delivery to remaining subscribers.
                    }
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                // Normal subscription disposal.
            }
        }
    }
}
