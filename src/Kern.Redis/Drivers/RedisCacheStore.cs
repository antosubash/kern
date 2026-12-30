using System.Diagnostics;
using Kern.Cache;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.Caching.Distributed;
using StackExchange.Redis;

namespace Kern.Redis.Drivers;

/// <summary>
/// Multi-node <see cref="IKernCacheStore"/> backed by Redis hashes, an expiry sorted set,
/// and atomic Lua scripts using Redis server <c>TIME</c> (or an injected <see cref="TimeProvider"/>
/// test hook). Uses native synchronous <see cref="IDatabase"/> calls for synchronous
/// <see cref="IDistributedCache"/> methods.
/// </summary>
public sealed class RedisCacheStore : IKernCacheStore, IAsyncDisposable, IDisposable
{
    private const int _batchSize = 500;

    private const string _getScript = """
        local nowMs
        if ARGV[2] == '1' then
            nowMs = tonumber(ARGV[3])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local row = redis.call('HMGET', KEYS[1], 'v', 'exp', 'sld', 'abs')
        local val = row[1]
        if val == false then
            redis.call('ZREM', KEYS[2], ARGV[1])
            return false
        end
        local expMs = tonumber(row[2])
        if expMs and expMs <= nowMs then
            redis.call('DEL', KEYS[1])
            redis.call('ZREM', KEYS[2], ARGV[1])
            return false
        end
        local sldMs = tonumber(row[3])
        if sldMs then
            local nextExp = nowMs + sldMs
            local absMs = tonumber(row[4])
            if absMs and absMs < nextExp then
                nextExp = absMs
            end
            redis.call('HSET', KEYS[1], 'exp', tostring(nextExp))
            redis.call('ZADD', KEYS[2], nextExp, ARGV[1])
            if ARGV[4] == '1' then
                redis.call('PEXPIREAT', KEYS[1], nextExp)
            end
        end
        return val
        """;

    private const string _setScript = """
        local nowMs
        if ARGV[2] == '1' then
            nowMs = tonumber(ARGV[3])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local hasAbsTs = ARGV[5] == '1'
        local absTsMs = tonumber(ARGV[6])
        local hasAbsRel = ARGV[7] == '1'
        local absRelMs = tonumber(ARGV[8])
        local hasSliding = ARGV[9] == '1'
        local slidingMs = tonumber(ARGV[10])
        local defaultMs = tonumber(ARGV[11])
        local absAt = nil
        local expAt = nil
        if hasAbsTs then
            absAt = absTsMs
            if hasSliding then
                expAt = math.min(absAt, nowMs + slidingMs)
            else
                expAt = absAt
            end
        elseif hasAbsRel then
            absAt = nowMs + absRelMs
            if hasSliding then
                expAt = math.min(absAt, nowMs + slidingMs)
            else
                expAt = absAt
            end
        elseif hasSliding then
            expAt = nowMs + slidingMs
        else
            absAt = nowMs + defaultMs
            expAt = absAt
        end
        if expAt <= nowMs then
            redis.call('DEL', KEYS[1])
            redis.call('ZREM', KEYS[2], ARGV[1])
            return 0
        end
        redis.call('DEL', KEYS[1])
        redis.call('HSET', KEYS[1], 'v', ARGV[4], 'exp', tostring(expAt))
        if hasSliding then
            redis.call('HSET', KEYS[1], 'sld', tostring(slidingMs))
        end
        if absAt ~= nil then
            redis.call('HSET', KEYS[1], 'abs', tostring(absAt))
        end
        redis.call('ZADD', KEYS[2], expAt, ARGV[1])
        if ARGV[12] == '1' then
            redis.call('PEXPIREAT', KEYS[1], expAt)
        end
        return 1
        """;

    private const string _refreshScript = """
        local nowMs
        if ARGV[2] == '1' then
            nowMs = tonumber(ARGV[3])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local row = redis.call('HMGET', KEYS[1], 'exp', 'sld', 'abs')
        if row[1] == false and row[2] == false and row[3] == false then
            redis.call('ZREM', KEYS[2], ARGV[1])
            return 0
        end
        local expMs = tonumber(row[1])
        if expMs and expMs <= nowMs then
            redis.call('DEL', KEYS[1])
            redis.call('ZREM', KEYS[2], ARGV[1])
            return 0
        end
        local sldMs = tonumber(row[2])
        if not sldMs then
            return 0
        end
        local nextExp = nowMs + sldMs
        local absMs = tonumber(row[3])
        if absMs and absMs < nextExp then
            nextExp = absMs
        end
        redis.call('HSET', KEYS[1], 'exp', tostring(nextExp))
        redis.call('ZADD', KEYS[2], nextExp, ARGV[1])
        if ARGV[4] == '1' then
            redis.call('PEXPIREAT', KEYS[1], nextExp)
        end
        return 1
        """;

    private const string _removeScript = """
        local deleted = redis.call('DEL', KEYS[1])
        redis.call('ZREM', KEYS[2], ARGV[1])
        return deleted
        """;

    private const string _countActiveScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        return redis.call('ZCOUNT', KEYS[1], '(' .. tostring(nowMs), '+inf')
        """;

    private const string _pruneBatchScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local expired = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', nowMs, 'LIMIT', 0, tonumber(ARGV[4]))
        local deleted = 0
        for i = 1, #expired do
            local member = expired[i]
            if redis.call('DEL', ARGV[3] .. member) > 0 then
                deleted = deleted + 1
            end
            redis.call('ZREM', KEYS[1], member)
        end
        return { #expired, deleted }
        """;

    private const string _clearBatchScript = """
        local members = redis.call('ZRANGE', KEYS[1], 0, tonumber(ARGV[2]) - 1)
        local deleted = 0
        for i = 1, #members do
            local member = members[i]
            if redis.call('DEL', ARGV[1] .. member) > 0 then
                deleted = deleted + 1
            end
            redis.call('ZREM', KEYS[1], member)
        end
        return { #members, deleted }
        """;

    private readonly IConnectionMultiplexer _connection;
    private readonly bool _ownsConnection;
    private readonly KernCacheOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly RedisKey _expiryIndexKey;
    private readonly string _entryKeyPrefix;
    private readonly RedisValue _useClientClockFlag;
    private readonly RedisValue _setNativeTtlFlag;
    private int _disposed;

    public RedisCacheStore(
        string connectionString,
        KernCacheOptions options,
        TimeProvider timeProvider,
        string keyPrefix = "kern",
        bool useClientClock = false)
        : this(
            ConnectionMultiplexer.Connect(
                KernRedisValidator.ParseAndValidateConnectionString(connectionString, nameof(connectionString))),
            options,
            timeProvider,
            keyPrefix,
            useClientClock,
            ownsConnection: true)
    {
    }

    public RedisCacheStore(
        IConnectionMultiplexer connection,
        KernCacheOptions options,
        TimeProvider timeProvider,
        string keyPrefix = "kern",
        bool useClientClock = false,
        bool ownsConnection = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernRedisValidator.ValidateKeyPrefix(keyPrefix);

        _connection = connection;
        _ownsConnection = ownsConnection;
        _options = options;
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _useClientClockFlag = useClientClock ? 1 : 0;
        _setNativeTtlFlag = useClientClock ? 0 : 1;

        // Hash tag keeps each entry hash and its expiry ZSET in the same Redis Cluster slot.
        string ns = string.IsNullOrEmpty(options.KeyPrefix)
            ? $"{{{keyPrefix}:cache}}"
            : $"{{{keyPrefix}:cache:{options.KeyPrefix}}}";

        _expiryIndexKey = $"{ns}:exp";
        _entryKeyPrefix = $"{ns}:e:";
    }

    public string DriverName => "redis";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public byte[]? Get(string key)
    {
        ThrowIfDisposed();
        string fullKey = NormalizeAndPrefixKey(key);
        using Activity? activity = StartCacheActivity("get");

        RedisResult result = _connection.GetDatabase().ScriptEvaluate(
            _getScript,
            [EntryKey(fullKey), _expiryIndexKey],
            [fullKey, _useClientClockFlag, CurrentClientNowMs(), _setNativeTtlFlag]);

        byte[]? value = result.IsNull ? null : (byte[]?)result;
        CompleteCacheActivity(activity, "get", value is null ? "miss" : "hit");
        return value;
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        ThrowIfDisposed();
        token.ThrowIfCancellationRequested();
        string fullKey = NormalizeAndPrefixKey(key);
        using Activity? activity = StartCacheActivity("get");

        RedisResult result = await _connection.GetDatabase().ScriptEvaluateAsync(
            _getScript,
            [EntryKey(fullKey), _expiryIndexKey],
            [fullKey, _useClientClockFlag, CurrentClientNowMs(), _setNativeTtlFlag]);

        byte[]? value = result.IsNull ? null : (byte[]?)result;
        CompleteCacheActivity(activity, "get", value is null ? "miss" : "hit");
        return value;
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        ThrowIfDisposed();
        string fullKey = NormalizeAndPrefixKey(key);
        ValidatePayloadSize(value);
        RedisValue[] args = BuildSetArgs(fullKey, value, options);
        using Activity? activity = StartCacheActivity("set");

        _ = _connection.GetDatabase().ScriptEvaluate(
            _setScript,
            [EntryKey(fullKey), _expiryIndexKey],
            args);

        CompleteCacheActivity(activity, "set", "ok");
    }

    public async Task SetAsync(
        string key,
        byte[] value,
        DistributedCacheEntryOptions options,
        CancellationToken token = default)
    {
        ThrowIfDisposed();
        token.ThrowIfCancellationRequested();
        string fullKey = NormalizeAndPrefixKey(key);
        ValidatePayloadSize(value);
        RedisValue[] args = BuildSetArgs(fullKey, value, options);
        using Activity? activity = StartCacheActivity("set");

        _ = await _connection.GetDatabase().ScriptEvaluateAsync(
            _setScript,
            [EntryKey(fullKey), _expiryIndexKey],
            args);

        CompleteCacheActivity(activity, "set", "ok");
    }

    public void Refresh(string key)
    {
        ThrowIfDisposed();
        string fullKey = NormalizeAndPrefixKey(key);
        using Activity? activity = StartCacheActivity("refresh");

        long affected = (long)_connection.GetDatabase().ScriptEvaluate(
            _refreshScript,
            [EntryKey(fullKey), _expiryIndexKey],
            [fullKey, _useClientClockFlag, CurrentClientNowMs(), _setNativeTtlFlag]);

        CompleteCacheActivity(activity, "refresh", affected > 0 ? "hit" : "miss");
    }

    public async Task RefreshAsync(string key, CancellationToken token = default)
    {
        ThrowIfDisposed();
        token.ThrowIfCancellationRequested();
        string fullKey = NormalizeAndPrefixKey(key);
        using Activity? activity = StartCacheActivity("refresh");

        long affected = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _refreshScript,
            [EntryKey(fullKey), _expiryIndexKey],
            [fullKey, _useClientClockFlag, CurrentClientNowMs(), _setNativeTtlFlag]);

        CompleteCacheActivity(activity, "refresh", affected > 0 ? "hit" : "miss");
    }

    public void Remove(string key)
    {
        ThrowIfDisposed();
        string fullKey = NormalizeAndPrefixKey(key);
        using Activity? activity = StartCacheActivity("remove");

        long affected = (long)_connection.GetDatabase().ScriptEvaluate(
            _removeScript,
            [EntryKey(fullKey), _expiryIndexKey],
            [fullKey]);

        CompleteCacheActivity(activity, "remove", affected > 0 ? "hit" : "miss");
    }

    public async Task RemoveAsync(string key, CancellationToken token = default)
    {
        ThrowIfDisposed();
        token.ThrowIfCancellationRequested();
        string fullKey = NormalizeAndPrefixKey(key);
        using Activity? activity = StartCacheActivity("remove");

        long affected = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _removeScript,
            [EntryKey(fullKey), _expiryIndexKey],
            [fullKey]);

        CompleteCacheActivity(activity, "remove", affected > 0 ? "hit" : "miss");
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using Activity? activity = StartCacheActivity("prune");

        IDatabase database = _connection.GetDatabase();
        long totalDeleted = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RedisResult[] pair = (RedisResult[])(await database.ScriptEvaluateAsync(
                _pruneBatchScript,
                [_expiryIndexKey],
                [_useClientClockFlag, CurrentClientNowMs(), _entryKeyPrefix, _batchSize]))!;

            long scanned = (long)pair[0];
            totalDeleted += (long)pair[1];
            if (scanned < _batchSize)
            {
                break;
            }
        }

        CompleteCacheActivity(activity, "prune", "ok");
        return checked((int)totalDeleted);
    }

    public async Task<int> ClearAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using Activity? activity = StartCacheActivity("clear");

        IDatabase database = _connection.GetDatabase();
        long totalDeleted = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RedisResult[] pair = (RedisResult[])(await database.ScriptEvaluateAsync(
                _clearBatchScript,
                [_expiryIndexKey],
                [_entryKeyPrefix, _batchSize]))!;

            long scanned = (long)pair[0];
            totalDeleted += (long)pair[1];
            if (scanned < _batchSize)
            {
                break;
            }
        }

        CompleteCacheActivity(activity, "clear", "ok");
        return checked((int)totalDeleted);
    }

    public async Task<long> CountActiveAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        using Activity? activity = StartCacheActivity("count");

        long count = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _countActiveScript,
            [_expiryIndexKey],
            [_useClientClockFlag, CurrentClientNowMs()]);

        CompleteCacheActivity(activity, "count", "ok");
        return count;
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

    private RedisKey EntryKey(string fullKey) => $"{_entryKeyPrefix}{fullKey}";

    private RedisValue CurrentClientNowMs() =>
        _useClientClock ? _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() : 0L;

    private string NormalizeAndPrefixKey(string key)
    {
        // Never echo cache keys in exception messages (Rule 14).
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Cache key must not be null, empty, or whitespace.", nameof(key));
        }

        if (key.Length > _options.MaximumKeyLength)
        {
            throw new ArgumentException(
                $"Cache key length exceeds the configured maximum of {_options.MaximumKeyLength} characters.",
                nameof(key));
        }

        return string.IsNullOrEmpty(_options.KeyPrefix) ? key : $"{_options.KeyPrefix}:{key}";
    }

    private void ValidatePayloadSize(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.LongLength > _options.MaximumPayloadBytes)
        {
            throw new ArgumentException(
                $"Cache value size exceeds the configured maximum of {_options.MaximumPayloadBytes} bytes.",
                nameof(value));
        }
    }

    private RedisValue[] BuildSetArgs(string fullKey, byte[] value, DistributedCacheEntryOptions? entryOptions)
    {
        bool hasAbsTimestamp = entryOptions?.AbsoluteExpiration is not null;
        long absTimestampMs = hasAbsTimestamp ? entryOptions!.AbsoluteExpiration!.Value.ToUnixTimeMilliseconds() : 0L;

        bool hasAbsInterval = !hasAbsTimestamp && entryOptions?.AbsoluteExpirationRelativeToNow is not null;
        long absIntervalMs = hasAbsInterval
            ? ToPositiveMillisecondsCeil(entryOptions!.AbsoluteExpirationRelativeToNow!.Value)
            : 0L;

        bool hasSliding = entryOptions?.SlidingExpiration is not null;
        long slidingMs = 0L;
        if (hasSliding)
        {
            TimeSpan sliding = entryOptions!.SlidingExpiration!.Value;
            if (sliding <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(entryOptions), "SlidingExpiration must be greater than zero.");
            }

            slidingMs = ToPositiveMillisecondsCeil(sliding);
        }

        long defaultMs = ToPositiveMillisecondsCeil(_options.DefaultExpiration);

        return
        [
            fullKey,
            _useClientClockFlag,
            CurrentClientNowMs(),
            value,
            hasAbsTimestamp ? 1 : 0,
            absTimestampMs,
            hasAbsInterval ? 1 : 0,
            absIntervalMs,
            hasSliding ? 1 : 0,
            slidingMs,
            defaultMs,
            _setNativeTtlFlag,
        ];
    }

    private static long ToPositiveMillisecondsCeil(TimeSpan duration)
    {
        double ms = Math.Ceiling(duration.TotalMilliseconds);
        if (ms <= 1d)
        {
            return 1L;
        }

        return ms >= long.MaxValue ? long.MaxValue : (long)ms;
    }

    private static Activity? StartCacheActivity(string operation)
    {
        Activity? activity = KernDiagnostics.CacheSource.StartActivity($"kern.cache.{operation}");
        activity?.SetTag("kern.cache.operation", operation);
        activity?.SetTag("kern.cache.driver", "redis");
        return activity;
    }

    private static void CompleteCacheActivity(Activity? activity, string operation, string outcome)
    {
        activity?.SetTag("kern.cache.outcome", outcome);

        TagList tags = new()
        {
            { "kern.cache.operation", operation },
            { "kern.cache.outcome", outcome },
            { "kern.cache.driver", "redis" },
        };
        KernDiagnostics.CacheOperations.Add(1, tags);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
