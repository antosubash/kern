using System.Globalization;
using Kern.Core.Maintenance;
using StackExchange.Redis;

namespace Kern.Redis.Drivers;

/// <summary>
/// Multi-node <see cref="IMaintenanceStore"/> backed by a Cluster-safe Redis hash
/// using atomic Lua scripts and Redis server <c>TIME</c> (or an injected <see cref="TimeProvider"/> test hook).
/// Stores only a SHA-256 hash of any bypass secret, never plaintext (Rule 14).
/// </summary>
public sealed class RedisMaintenanceStore : IMaintenanceStore, IAsyncDisposable, IDisposable
{
    private const string _enableScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        redis.call('HSET', KEYS[1],
            'en', '1',
            'ra', ARGV[3],
            'hm', ARGV[4],
            'msg', ARGV[5],
            'bsh', ARGV[6],
            'pw', ARGV[7],
            'ua', tostring(nowMs))
        return nowMs
        """;

    private const string _disableScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        redis.call('HSET', KEYS[1],
            'en', '0',
            'ra', '60',
            'hm', '0',
            'msg', '',
            'bsh', '',
            'pw', '0',
            'ua', tostring(nowMs))
        return nowMs
        """;

    private static readonly RedisValue[] _stateFields = ["en", "ra", "hm", "msg", "bsh", "pw", "ua"];

    private readonly IConnectionMultiplexer _connection;
    private readonly bool _ownsConnection;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly RedisKey _stateKey;
    private readonly RedisValue _useClientClockFlag;
    private int _disposed;

    public RedisMaintenanceStore(
        string connectionString,
        TimeProvider timeProvider,
        string keyPrefix = "kern",
        bool useClientClock = false)
        : this(
            ConnectionMultiplexer.Connect(
                KernRedisValidator.ParseAndValidateConnectionString(connectionString, nameof(connectionString))),
            timeProvider,
            keyPrefix,
            useClientClock,
            ownsConnection: true)
    {
    }

    public RedisMaintenanceStore(
        IConnectionMultiplexer connection,
        TimeProvider timeProvider,
        string keyPrefix = "kern",
        bool useClientClock = false,
        bool ownsConnection = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernRedisValidator.ValidateKeyPrefix(keyPrefix);

        _connection = connection;
        _ownsConnection = ownsConnection;
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _useClientClockFlag = useClientClock ? 1 : 0;

        // Use a Redis hash tag so the key always hashes to a single cluster slot.
        _stateKey = $"{{{keyPrefix}:maint}}:state";
    }

    public string DriverName => "redis";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<MaintenanceState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        RedisValue[] values = await _connection.GetDatabase().HashGetAsync(_stateKey, _stateFields);
        if (values[0].IsNull)
        {
            return MaintenanceState.Disabled(_timeProvider.GetUtcNow());
        }

        bool isEnabled = values[0] == "1";
        int retryAfterSeconds = values[1].TryParse(out int parsedRetry)
            ? parsedRetry
            : KernMaintenanceValidation.DefaultRetryAfterSeconds;
        bool hasMessage = values[2] == "1";
        string? message = hasMessage && !values[3].IsNull ? (string)values[3]! : null;
        string? rawHash = values[4].IsNull ? null : (string)values[4]!;
        string? bypassSecretHash = string.IsNullOrEmpty(rawHash) ? null : rawHash;
        bool pauseQueueWorkers = values[5] == "1";
        DateTimeOffset updatedAt = values[6].TryParse(out long updatedMs)
            ? DateTimeOffset.FromUnixTimeMilliseconds(updatedMs)
            : _timeProvider.GetUtcNow();

        return new MaintenanceState(
            isEnabled,
            retryAfterSeconds,
            message,
            bypassSecretHash,
            pauseQueueWorkers,
            updatedAt);
    }

    public async Task<MaintenanceState> EnableAsync(
        int retryAfterSeconds,
        string? message,
        string? bypassSecretHash,
        bool pauseQueueWorkers,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernMaintenanceValidation.ValidateRetryAfter(retryAfterSeconds);
        string? normalizedMessage = KernMaintenanceValidation.NormalizeAndValidateMessage(message);
        KernMaintenanceValidation.ValidateSecretHash(bypassSecretHash);

        long nowMs = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _enableScript,
            [_stateKey],
            [
                _useClientClockFlag,
                CurrentClientNowMs(),
                retryAfterSeconds.ToString(CultureInfo.InvariantCulture),
                normalizedMessage is not null ? "1" : "0",
                normalizedMessage ?? string.Empty,
                bypassSecretHash ?? string.Empty,
                pauseQueueWorkers ? "1" : "0",
            ]);

        return new MaintenanceState(
            IsEnabled: true,
            RetryAfterSeconds: retryAfterSeconds,
            Message: normalizedMessage,
            BypassSecretHash: bypassSecretHash,
            PauseQueueWorkers: pauseQueueWorkers,
            UpdatedAt: DateTimeOffset.FromUnixTimeMilliseconds(nowMs));
    }

    public async Task<MaintenanceState> DisableAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        long nowMs = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _disableScript,
            [_stateKey],
            [_useClientClockFlag, CurrentClientNowMs()]);

        return MaintenanceState.Disabled(DateTimeOffset.FromUnixTimeMilliseconds(nowMs));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsConnection)
        {
            _connection.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsConnection)
        {
            await _connection.DisposeAsync();
        }
    }

    private RedisValue CurrentClientNowMs() =>
        _useClientClock ? _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() : 0L;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
