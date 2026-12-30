using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Kern.Data;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Realtime.Drivers;

public sealed partial class PostgresRealtimeBackplane : IRealtimeBackplane, IAsyncDisposable
{
    private const string _notifySql = "SELECT pg_notify(@channel, @payload);";
    private const int _minPayloadBytes = 256;
    private const int _maxAllowedPayloadBytes = 7500;
    private const int _maxJitterCapMs = 100;

    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly NpgsqlDataSource _dataSource;
    private readonly string _listenConnectionString;
    private readonly string _postgresChannel;
    private readonly string _listenSql;
    private readonly int _maxPayloadBytes;
    private readonly TimeSpan _reconnectMin;
    private readonly TimeSpan _reconnectMax;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PostgresRealtimeBackplane> _logger;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<long, SubscriberState> _subscribers = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TaskCompletionSource _listenerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long _nextSubscriberId;
    private Task? _listenTask;
    private int _disposed;

    public PostgresRealtimeBackplane(
        string connectionString,
        KernRealtimeOptions options,
        TimeProvider timeProvider,
        ILogger<PostgresRealtimeBackplane> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        KernPostgresValidator.Validate(new KernPostgresOptions
        {
            ConnectionString = connectionString,
        });

        if (string.IsNullOrEmpty(options.PostgresChannel) || !PostgresChannelRegex().IsMatch(options.PostgresChannel))
        {
            throw new ArgumentException(
                "PostgresChannel must match ^[a-z][a-z0-9_]{0,62}$.",
                nameof(options));
        }

        if (options.MaxPayloadBytes is < _minPayloadBytes or > _maxAllowedPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxPayloadBytes,
                $"MaxPayloadBytes must be between {_minPayloadBytes} and {_maxAllowedPayloadBytes}.");
        }

        if (options.ReconnectMin <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.ReconnectMin,
                "ReconnectMin must be greater than TimeSpan.Zero.");
        }

        if (options.ReconnectMax < options.ReconnectMin)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.ReconnectMax,
                "ReconnectMax must be greater than or equal to ReconnectMin.");
        }

        _dataSource = NpgsqlDataSource.Create(connectionString);
        // Keep the LISTEN connection out of the pool so session state never leaks onto pooled callers.
        _listenConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
        }.ConnectionString;
        _postgresChannel = options.PostgresChannel;
        _listenSql = $"LISTEN {_postgresChannel};";
        _maxPayloadBytes = options.MaxPayloadBytes;
        _reconnectMin = options.ReconnectMin;
        _reconnectMax = options.ReconnectMax;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task PublishAsync(RealtimeMessage message, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(message);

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

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_notifySql, connection);
        command.Parameters.Add("channel", NpgsqlDbType.Text).Value = _postgresChannel;
        command.Parameters.Add("payload", NpgsqlDbType.Text).Value = json;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IAsyncDisposable> SubscribeAsync(
        Func<RealtimeMessage, CancellationToken, ValueTask> handler,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(handler);

        long id = Interlocked.Increment(ref _nextSubscriberId);
        SubscriberState subscriber = new(handler, _logger);
        subscriber.Start();
        _subscribers.TryAdd(id, subscriber);

        bool disposedDuringStart = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                disposedDuringStart = true;
            }
            else
            {
                _listenTask ??= Task.Run(() => RunListenLoopAsync(_disposeCts.Token), CancellationToken.None);
            }
        }

        if (disposedDuringStart)
        {
            _subscribers.TryRemove(id, out _);
            await subscriber.DisposeAsync();
        }

        ObjectDisposedException.ThrowIf(disposedDuringStart, this);

        try
        {
            await _listenerReady.Task.WaitAsync(cancellationToken);
        }
        catch
        {
            _subscribers.TryRemove(id, out _);
            await subscriber.DisposeAsync();
            throw;
        }

        return new Subscription(this, id, subscriber);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _disposeCts.CancelAsync();
        _listenerReady.TrySetCanceled(_disposeCts.Token);

        Task? listenTask;
        lock (_gate)
        {
            listenTask = _listenTask;
        }

        if (listenTask is not null)
        {
            try
            {
                await listenTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        foreach (KeyValuePair<long, SubscriberState> entry in _subscribers)
        {
            if (_subscribers.TryRemove(entry.Key, out SubscriberState? subscriber))
            {
                await subscriber.DisposeAsync();
            }
        }

        _disposeCts.Dispose();
        await _dataSource.DisposeAsync();
    }

    private async Task RunListenLoopAsync(CancellationToken stoppingToken)
    {
        TimeSpan delay = _reconnectMin;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using NpgsqlConnection listenConnection = new(_listenConnectionString);
                listenConnection.Notification += OnNotification;

                try
                {
                    await listenConnection.OpenAsync(stoppingToken);

                    // Identifiers cannot be parameterized in LISTEN; _postgresChannel is validated against ^[a-z][a-z0-9_]{0,62}$.
#pragma warning disable CA2100
                    await using (NpgsqlCommand listenCommand = new(_listenSql, listenConnection))
#pragma warning restore CA2100
                    {
                        await listenCommand.ExecuteNonQueryAsync(stoppingToken);
                    }

                    delay = _reconnectMin;
                    _listenerReady.TrySetResult();

                    while (!stoppingToken.IsCancellationRequested)
                    {
                        await listenConnection.WaitAsync(stoppingToken);
                    }
                }
                finally
                {
                    listenConnection.Notification -= OnNotification;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or EndOfStreamException or TimeoutException)
            {
                TimeSpan sleepDelay = ComputeJitteredDelay(delay);
                LogListenReconnect(_logger, ex.GetType().Name, (long)sleepDelay.TotalMilliseconds);

                try
                {
                    await Task.Delay(sleepDelay, _timeProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                double doubledMs = delay.TotalMilliseconds * 2d;
                delay = doubledMs >= _reconnectMax.TotalMilliseconds
                    ? _reconnectMax
                    : TimeSpan.FromMilliseconds(doubledMs);
            }
        }
    }

    private void OnNotification(object sender, NpgsqlNotificationEventArgs e)
    {
        if (!string.Equals(e.Channel, _postgresChannel, StringComparison.Ordinal))
        {
            return;
        }

        RealtimeMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<RealtimeMessage>(e.Payload, _serializerOptions);
        }
        catch (JsonException)
        {
            LogInvalidEnvelope(_logger, _postgresChannel);
            return;
        }

        if (message is null
            || !IsValidChannel(message.Channel)
            || string.IsNullOrEmpty(message.Event)
            || !EventRegex().IsMatch(message.Event))
        {
            LogInvalidEnvelope(_logger, _postgresChannel);
            return;
        }

        foreach (SubscriberState subscriber in _subscribers.Values)
        {
            // Never invoke user handlers on Npgsql's read thread.
            subscriber.Enqueue(message);
        }
    }

    private TimeSpan ComputeJitteredDelay(TimeSpan baseDelay)
    {
        int maxJitterMs = (int)Math.Min(_maxJitterCapMs, Math.Max(1, baseDelay.TotalMilliseconds * 0.25));
        int jitterMs = RandomNumberGenerator.GetInt32(0, maxJitterMs + 1);
        TimeSpan candidate = baseDelay + TimeSpan.FromMilliseconds(jitterMs);
        return candidate > _reconnectMax ? _reconnectMax : candidate;
    }

    private static bool IsValidChannel(string? channel)
    {
        if (string.Equals(channel, KernRealtimeControl.ControlChannel, StringComparison.Ordinal))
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

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PostgresChannelRegex();

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelRegex();

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EventRegex();

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "Realtime LISTEN connection failed ({ExceptionType}); reconnecting in {DelayMs}ms.")]
    private static partial void LogListenReconnect(ILogger logger, string exceptionType, long delayMs);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "Received invalid realtime notification envelope on channel {PostgresChannel}; message was dropped.")]
    private static partial void LogInvalidEnvelope(ILogger logger, string postgresChannel);

    [LoggerMessage(
        EventId = 3,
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
        private readonly PostgresRealtimeBackplane _owner;
        private readonly long _id;
        private readonly SubscriberState _subscriber;
        private int _disposed;

        public Subscription(PostgresRealtimeBackplane owner, long id, SubscriberState subscriber)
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
