using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Kern.Core.Diagnostics;
using Kern.RateLimiting;
using StackExchange.Redis;

namespace Kern.Redis.Drivers;

/// <summary>
/// Multi-node <see cref="IRateLimitStore"/> backed by atomic Redis Lua fixed-window scripts
/// using Redis server <c>TIME</c> (or an injected <see cref="TimeProvider"/> test hook).
/// Redis keyspace identifiers use SHA-256 hashes of partition keys so raw client identifiers
/// and IP addresses never appear in Redis key listings (Rule 14).
/// </summary>
public sealed class RedisRateLimitStore : IRateLimitStore, IAsyncDisposable, IDisposable
{
    private const int _maxPartitionKeyLength = 256;
    private const int _maxListLimit = 1000;
    private const int _batchSize = 500;
    private static readonly TimeSpan _minStoreWindow = TimeSpan.FromMilliseconds(1);

    private const string _tryAcquireScript = """
        local nowMs
        if ARGV[7] == '1' then
            nowMs = tonumber(ARGV[8])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local windowMs = tonumber(ARGV[6])
        local windowStartMs = math.floor(nowMs / windowMs) * windowMs
        local windowEndMs = windowStartMs + windowMs
        local member = ARGV[2] .. ':' .. tostring(windowStartMs)
        local bucketKey = ARGV[1] .. member
        local current = tonumber(redis.call('HGET', bucketKey, 'c')) or 0
        local permitLimit = tonumber(ARGV[4])
        local permitCount = tonumber(ARGV[5])
        if permitCount <= permitLimit - current then
            local nextCount = current + permitCount
            redis.call('HSET', bucketKey, 'c', tostring(nextCount), 'ws', tostring(windowStartMs), 'we', tostring(windowEndMs), 'pk', ARGV[3], 'pkh', ARGV[2])
            redis.call('ZADD', KEYS[1], windowEndMs, member)
            redis.call('SADD', KEYS[2], member)
            if ARGV[9] == '1' then
                local expireAt = windowEndMs + 1000
                redis.call('PEXPIREAT', bucketKey, expireAt)
                local currentTtl = redis.call('PTTL', KEYS[2])
                if currentTtl < (expireAt - nowMs) then
                    redis.call('PEXPIREAT', KEYS[2], expireAt)
                end
            end
            return { 1, nextCount, windowEndMs, nowMs }
        end
        return { 0, current, windowEndMs, nowMs }
        """;

    private const string _pruneBatchScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local expired = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', nowMs, 'LIMIT', 0, tonumber(ARGV[5]))
        local deleted = 0
        for i = 1, #expired do
            local member = expired[i]
            local bucketKey = ARGV[3] .. member
            local pkh = redis.call('HGET', bucketKey, 'pkh')
            if redis.call('DEL', bucketKey) > 0 then
                deleted = deleted + 1
            end
            if pkh then
                redis.call('SREM', ARGV[4] .. pkh, member)
            end
            redis.call('ZREM', KEYS[1], member)
        end
        return { #expired, deleted }
        """;

    private const string _resetPartitionScript = """
        local members = redis.call('SMEMBERS', KEYS[2])
        local deleted = 0
        for i = 1, #members do
            local member = members[i]
            if redis.call('DEL', ARGV[1] .. member) > 0 then
                deleted = deleted + 1
            end
            redis.call('ZREM', KEYS[1], member)
        end
        redis.call('DEL', KEYS[2])
        return deleted
        """;

    private const string _listActiveScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local members = redis.call('ZRANGEBYSCORE', KEYS[1], '(' .. tostring(nowMs), '+inf')
        local rows = {}
        for i = 1, #members do
            local member = members[i]
            local vals = redis.call('HMGET', ARGV[3] .. member, 'pk', 'c', 'ws', 'we')
            if vals[1] and vals[2] and vals[3] and vals[4] then
                local we = tonumber(vals[4])
                if we > nowMs then
                    rows[#rows + 1] = { vals[1], tonumber(vals[2]), tonumber(vals[3]), we }
                end
            else
                redis.call('ZREM', KEYS[1], member)
            end
        end
        return rows
        """;

    private readonly IConnectionMultiplexer _connection;
    private readonly bool _ownsConnection;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly RedisKey _activeIndexKey;
    private readonly string _bucketKeyPrefix;
    private readonly string _partitionSetPrefix;
    private readonly RedisValue _useClientClockFlag;
    private readonly RedisValue _setNativeTtlFlag;
    private int _disposed;

    public RedisRateLimitStore(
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

    public RedisRateLimitStore(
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
        _setNativeTtlFlag = useClientClock ? 0 : 1;

        string ns = $"{{{keyPrefix}:rl}}";
        _activeIndexKey = $"{ns}:active";
        _bucketKeyPrefix = $"{ns}:b:";
        _partitionSetPrefix = $"{ns}:p:";
    }

    public string DriverName => "redis";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<RateLimitAcquireResult> TryAcquireFixedWindowAsync(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int permitCount = 1,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ValidateAcquireArguments(partitionKey, permitLimit, window, permitCount);

        double rawWindowMs = Math.Ceiling(window.TotalMilliseconds);
        long windowMs = rawWindowMs <= 1d
            ? 1L
            : rawWindowMs >= long.MaxValue ? long.MaxValue : (long)rawWindowMs;
        string partitionHash = ComputePartitionHash(partitionKey);

        using Activity? activity = KernDiagnostics.RateLimitingSource.StartActivity("kern.ratelimit.store_acquire");
        activity?.SetTag("kern.ratelimit.driver", "redis");

        RedisResult[] response = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            _tryAcquireScript,
            [_activeIndexKey, $"{_partitionSetPrefix}{partitionHash}"],
            [
                _bucketKeyPrefix,
                partitionHash,
                partitionKey,
                permitLimit,
                permitCount,
                windowMs,
                _useClientClockFlag,
                CurrentClientNowMs(),
                _setNativeTtlFlag,
            ]))!;

        bool acquired = (long)response[0] == 1;
        int currentCount = checked((int)(long)response[1]);
        DateTimeOffset windowEnd = DateTimeOffset.FromUnixTimeMilliseconds((long)response[2]);
        DateTimeOffset serverNow = DateTimeOffset.FromUnixTimeMilliseconds((long)response[3]);
        TimeSpan retryAfter = !acquired && windowEnd > serverNow
            ? windowEnd - serverNow
            : TimeSpan.Zero;

        string outcome = acquired ? "acquired" : "rejected";
        activity?.SetTag("kern.ratelimit.outcome", outcome);

        // Never emit partition keys, IP addresses, or user IDs in traces or metrics (Rule 14).
        TagList tags = new()
        {
            { "kern.ratelimit.driver", "redis" },
            { "kern.ratelimit.outcome", outcome },
        };
        KernDiagnostics.RateLimitDecisions.Add(1, tags);

        return new RateLimitAcquireResult(acquired, currentCount, permitLimit, windowEnd, retryAfter);
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        IDatabase database = _connection.GetDatabase();
        long totalDeleted = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RedisResult[] pair = (RedisResult[])(await database.ScriptEvaluateAsync(
                _pruneBatchScript,
                [_activeIndexKey],
                [_useClientClockFlag, CurrentClientNowMs(), _bucketKeyPrefix, _partitionSetPrefix, _batchSize]))!;

            long scanned = (long)pair[0];
            totalDeleted += (long)pair[1];
            if (scanned < _batchSize)
            {
                break;
            }
        }

        return checked((int)totalDeleted);
    }

    public async Task<bool> ResetPartitionAsync(string partitionKey, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePartitionKey(partitionKey);

        string partitionHash = ComputePartitionHash(partitionKey);
        long deleted = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _resetPartitionScript,
            [_activeIndexKey, $"{_partitionSetPrefix}{partitionHash}"],
            [_bucketKeyPrefix]);

        return deleted > 0;
    }

    public async Task<IReadOnlyList<RateLimitBucketSummary>> ListActiveAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, _maxListLimit);

        RedisResult[] rows = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            _listActiveScript,
            [_activeIndexKey],
            [_useClientClockFlag, CurrentClientNowMs(), _bucketKeyPrefix]))!;

        List<RateLimitBucketSummary> summaries = new(rows.Length);
        foreach (RedisResult row in rows)
        {
            RedisResult[] fields = (RedisResult[])row!;
            summaries.Add(new RateLimitBucketSummary(
                (string)fields[0]!,
                checked((int)(long)fields[1]),
                DateTimeOffset.FromUnixTimeMilliseconds((long)fields[2]),
                DateTimeOffset.FromUnixTimeMilliseconds((long)fields[3])));
        }

        return
        [
            .. summaries
                .OrderByDescending(static s => s.HitCount)
                .ThenByDescending(static s => s.WindowEnd)
                .Take(limit),
        ];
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

    private static string ComputePartitionHash(string partitionKey)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(partitionKey));
        return Convert.ToHexStringLower(hash);
    }

    private static void ValidateAcquireArguments(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int permitCount)
    {
        ValidatePartitionKey(partitionKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);

        if (window < _minStoreWindow)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "Window must be at least 1 millisecond.");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitCount);
    }

    private static void ValidatePartitionKey(string partitionKey)
    {
        // Never echo partition keys in exception messages (Rule 14).
        if (string.IsNullOrWhiteSpace(partitionKey))
        {
            throw new ArgumentException("Partition key must not be null, empty, or whitespace.", nameof(partitionKey));
        }

        if (partitionKey.Length > _maxPartitionKeyLength)
        {
            throw new ArgumentException(
                $"Partition key length must not exceed {_maxPartitionKeyLength} characters.",
                nameof(partitionKey));
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
