using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Kern.Realtime;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Kern.Redis.Drivers;

/// <summary>
/// Multi-node <see cref="IRealtimeBackplane"/> backed by Redis Pub/Sub.
/// Relies on <see cref="IConnectionMultiplexer"/> for connection multiplexing and automatic reconnect,
/// enforces envelope validation and UTF-8 payload byte-size limits, and fans messages out to per-subscriber
/// bounded-free async drain loops so handlers never block Redis reader threads.
/// </summary>
public sealed partial class RedisRealtimeBackplane : IRealtimeBackplane, IAsyncDisposable
{
    private const int _minPayloadBytes = 256;
    private const int _maxAllowedPayloadBytes = 1_048_576;

    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IConnectionMultiplexer _connection;
    private readonly bool _ownsConnection;
    private readonly RedisChannel _redisChannel;
    private readonly string _redisChannelName;
    private readonly int _maxPayloadBytes;
    private readonly ILogger<RedisRealtimeBackplane> _logger;
    private readonly SemaphoreSlim _subscribeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, SubscriberState> _subscribers = new();

    private ChannelMessageQueue? _queue;
    private long _nextSubscriberId;
    private int _disposed;

    public RedisRealtimeBackplane(
        string connectionString,
        string keyPrefix,
        int maxPayloadBytes,
        ILogger<RedisRealtimeBackplane> logger)
        : this(
            ConnectionMultiplexer.Connect(
                KernRedisValidator.ParseAndValidateConnectionString(connectionString, nameof(connectionString))),
            keyPrefix,
            maxPayloadBytes,
            logger,
            ownsConnection: true)
    {
    }

    public RedisRealtimeBackplane(
        IConnectionMultiplexer connection,
        string keyPrefix,
        int maxPayloadBytes,
        ILogger<RedisRealtimeBackplane> logger,
        bool ownsConnection = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(logger);
        KernRedisValidator.ValidateKeyPrefix(keyPrefix);

        if (maxPayloadBytes is < _minPayloadBytes or > _maxAllowedPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxPayloadBytes),
                maxPayloadBytes,
                $"MaxPayloadBytes must be between {_minPayloadBytes} and {_maxAllowedPayloadBytes}.");
        }

        _connection = connection;
        _ownsConnection = ownsConnection;
        _redisChannelName = $"{keyPrefix}:realtime:messages";
        _redisChannel = RedisChannel.Literal(_redisChannelName);
        _maxPayloadBytes = maxPayloadBytes;
        _logger = logger;
    }

    public async Task PublishAsync(RealtimeMessage message, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsValidChannel(message.Channel))
        {
            throw new ArgumentException(
                "Channel must match ^[a-z][a-z0-9:._-]{0,127}$ with no empty segments.",
                nameof(message));
        }

        if (string.IsNullOrEmpty(message.Event) || !EventRegex().IsMatch(message.Event))
        {
            throw new ArgumentException(
                "Event must match ^[a-z][a-z0-9:._-]{0,63}$.",
                nameof(message));
        }

        string json = JsonSerializer.Serialize(message, _serializerOptions);
        int byteCount = Encoding.UTF8.GetByteCount(json);
        if (byteCount > _maxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(message),
                byteCount,
                $"Serialized realtime envelope exceeds the maximum allowed size of {_maxPayloadBytes} UTF-8 bytes.");
        }

        _ = await _connection.GetSubscriber().PublishAsync(_redisChannel, json);
    }

    public async Task<IAsyncDisposable> SubscribeAsync(
        Func<RealtimeMessage, CancellationToken, ValueTask> handler,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(handler);
        cancellationToken.ThrowIfCancellationRequested();

        long id = Interlocked.Increment(ref _nextSubscriberId);
        SubscriberState subscriber = new(handler, _logger);
        subscriber.Start();
        _subscribers.TryAdd(id, subscriber);

        try
        {
            await EnsureSubscribedAsync(cancellationToken);
        }
        catch
        {
            _subscribers.TryRemove(id, out _);
            await subscriber.DisposeAsync();
            throw;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            _subscribers.TryRemove(id, out _);
            await subscriber.DisposeAsync();
            throw new ObjectDisposedException(nameof(RedisRealtimeBackplane));
        }

        return new Subscription(this, id, subscriber);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ChannelMessageQueue? queue;
        await _subscribeGate.WaitAsync();
        try
        {
            queue = _queue;
            _queue = null;
        }
        finally
        {
            _subscribeGate.Release();
        }

        if (queue is not null)
        {
            await queue.UnsubscribeAsync();
        }

        foreach (KeyValuePair<long, SubscriberState> entry in _subscribers)
        {
            if (_subscribers.TryRemove(entry.Key, out SubscriberState? subscriber))
            {
                await subscriber.DisposeAsync();
            }
        }

        _subscribeGate.Dispose();

        if (_ownsConnection)
        {
            await _connection.DisposeAsync();
        }
    }

    private async Task EnsureSubscribedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _queue) is not null)
        {
            return;
        }

        await _subscribeGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_queue is not null)
            {
                return;
            }

            ChannelMessageQueue queue = await _connection.GetSubscriber().SubscribeAsync(_redisChannel);
            queue.OnMessage(OnMessage);
            _queue = queue;
        }
        finally
        {
            _subscribeGate.Release();
        }
    }

    private void OnMessage(ChannelMessage channelMessage)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        string? payload = channelMessage.Message;
        if (string.IsNullOrEmpty(payload))
        {
            LogInvalidEnvelope(_logger, _redisChannelName);
            return;
        }

        RealtimeMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<RealtimeMessage>(payload, _serializerOptions);
        }
        catch (JsonException)
        {
            LogInvalidEnvelope(_logger, _redisChannelName);
            return;
        }

        if (message is null
            || !IsValidChannel(message.Channel)
            || string.IsNullOrEmpty(message.Event)
            || !EventRegex().IsMatch(message.Event))
        {
            LogInvalidEnvelope(_logger, _redisChannelName);
            return;
        }

        foreach (SubscriberState subscriber in _subscribers.Values)
        {
            // Never invoke user handlers on StackExchange.Redis's dispatch queue.
            subscriber.Enqueue(message);
        }
    }

    private static bool IsValidChannel(string? channel)
    {
        if (string.Equals(channel, "_kern:control", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrEmpty(channel) || !ChannelRegex().IsMatch(channel))
        {
            return false;
        }

        return channel[^1] is not (':' or '.')
            && !channel.Contains("::", StringComparison.Ordinal)
            && !channel.Contains("..", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelRegex();

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EventRegex();

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "Received invalid realtime envelope on Redis channel {RedisChannel}; message was dropped.")]
    private static partial void LogInvalidEnvelope(ILogger logger, string redisChannel);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "Realtime backplane subscriber handler failed ({ExceptionType}).")]
    private static partial void LogSubscriberFailure(ILogger logger, string exceptionType);

    private sealed class SubscriberState : IAsyncDisposable
    {
        private readonly Func<RealtimeMessage, CancellationToken, ValueTask> _handler;
        private readonly ILogger _logger;
        private readonly Channel<RealtimeMessage> _channel = Channel.CreateUnbounded<RealtimeMessage>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        private readonly CancellationTokenSource _cts = new();

        private Task? _drainTask;
        private int _stopped;

        public SubscriberState(Func<RealtimeMessage, CancellationToken, ValueTask> handler, ILogger logger)
        {
            _handler = handler;
            _logger = logger;
        }

        public void Start() => _drainTask = Task.Run(DrainAsync, CancellationToken.None);

        public void Enqueue(RealtimeMessage message) => _channel.Writer.TryWrite(message);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            _channel.Writer.TryComplete();
            await _cts.CancelAsync();

            if (_drainTask is not null)
            {
                try
                {
                    await _drainTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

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
                        break;
                    }
#pragma warning disable CA1031 // Isolate individual subscriber failures so one handler cannot break the drain loop.
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        LogSubscriberFailure(_logger, ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
            }
        }
    }

    private sealed class Subscription : IAsyncDisposable
    {
        private readonly RedisRealtimeBackplane _owner;
        private readonly long _id;
        private readonly SubscriberState _subscriber;
        private int _disposed;

        public Subscription(RedisRealtimeBackplane owner, long id, SubscriberState subscriber)
        {
            _owner = owner;
            _id = id;
            _subscriber = subscriber;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner._subscribers.TryRemove(_id, out _);
            await _subscriber.DisposeAsync();
        }
    }
}
