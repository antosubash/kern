using Kern.Core.Locks;
using StackExchange.Redis;

namespace Kern.Redis.Drivers;

/// <summary>
/// Multi-node <see cref="ILockStore"/> backed by atomic Redis Lua scripts using Redis server
/// <c>TIME</c> (or an injected <see cref="TimeProvider"/> test hook). Lock names are hashed with
/// SHA-256 before entering Redis so raw lock names never appear in keys or values (Rule 14).
/// Fencing counters have no TTL so tokens strictly increase forever across releases and expiries.
/// </summary>
public sealed class RedisLockStore : ILockStore, IAsyncDisposable, IDisposable
{
    private const string _tryAcquireScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local existingExpires = redis.call('HGET', KEYS[2], 'ea')
        if existingExpires and tonumber(existingExpires) > nowMs then
            return { 0, 0, 0 }
        end
        local token = redis.call('INCR', KEYS[1])
        local expiresAtMs = nowMs + tonumber(ARGV[3])
        redis.call('HSET', KEYS[2], 'nh', ARGV[5], 'ot', ARGV[4], 'ft', tostring(token), 'aa', tostring(nowMs), 'ea', tostring(expiresAtMs))
        redis.call('ZADD', KEYS[3], expiresAtMs, ARGV[5])
        if ARGV[6] == '1' then
            redis.call('PEXPIREAT', KEYS[2], expiresAtMs + 1000)
        end
        return { 1, token, expiresAtMs }
        """;

    private const string _renewScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local vals = redis.call('HMGET', KEYS[1], 'ot', 'ft', 'ea')
        if not vals[1] or not vals[2] or not vals[3] then
            return { 0, 0, 0 }
        end
        if vals[1] ~= ARGV[4] or tonumber(vals[2]) ~= tonumber(ARGV[5]) or tonumber(vals[3]) <= nowMs then
            return { 0, 0, 0 }
        end
        local expiresAtMs = nowMs + tonumber(ARGV[3])
        redis.call('HSET', KEYS[1], 'ea', tostring(expiresAtMs))
        redis.call('ZADD', KEYS[2], expiresAtMs, ARGV[6])
        if ARGV[7] == '1' then
            redis.call('PEXPIREAT', KEYS[1], expiresAtMs + 1000)
        end
        return { 1, tonumber(vals[2]), expiresAtMs }
        """;

    private const string _releaseScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local vals = redis.call('HMGET', KEYS[1], 'ot', 'ft', 'ea')
        if not vals[1] or not vals[2] or not vals[3] then
            return 0
        end
        if vals[1] ~= ARGV[3] or tonumber(vals[2]) ~= tonumber(ARGV[4]) or tonumber(vals[3]) <= nowMs then
            return 0
        end
        redis.call('DEL', KEYS[1])
        redis.call('ZREM', KEYS[2], ARGV[5])
        return 1
        """;

    private const string _forceReleaseScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local existingExpires = redis.call('HGET', KEYS[1], 'ea')
        redis.call('DEL', KEYS[1])
        redis.call('ZREM', KEYS[2], ARGV[3])
        if existingExpires and tonumber(existingExpires) > nowMs then
            return 1
        end
        return 0
        """;

    private const string _listActiveScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', nowMs)
        local members = redis.call('ZRANGEBYSCORE', KEYS[1], '(' .. tostring(nowMs), '+inf')
        local rows = {}
        for i = 1, #members do
            local member = members[i]
            local vals = redis.call('HMGET', ARGV[3] .. member, 'nh', 'ot', 'ft', 'aa', 'ea')
            if vals[1] and vals[2] and vals[3] and vals[4] and vals[5] then
                local ea = tonumber(vals[5])
                if ea > nowMs then
                    rows[#rows + 1] = { vals[1], vals[2], tonumber(vals[3]), tonumber(vals[4]), ea }
                else
                    redis.call('ZREM', KEYS[1], member)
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
    private readonly string _fenceKeyPrefix;
    private readonly string _leaseKeyPrefix;
    private readonly RedisKey _activeIndexKey;
    private readonly RedisValue _useClientClockFlag;
    private readonly RedisValue _setNativeTtlFlag;
    private int _disposed;

    public RedisLockStore(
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

    public RedisLockStore(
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

        // Use a Redis hash tag so multi-key Lua scripts always share one cluster slot.
        string ns = $"{{{keyPrefix}:lock}}";
        _fenceKeyPrefix = $"{ns}:fence:";
        _leaseKeyPrefix = $"{ns}:lease:";
        _activeIndexKey = $"{ns}:active";
    }

    public string DriverName => "redis";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<LockAcquireResult> TryAcquireAsync(
        string name,
        Guid ownerToken,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateName(name);
        KernLockValidation.ValidateTtl(ttl);

        string nameHash = KernLockValidation.ComputeNameHash(name);
        long ttlMs = ToPositiveMilliseconds(ttl);

        RedisResult[] response = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            _tryAcquireScript,
            [$"{_fenceKeyPrefix}{nameHash}", $"{_leaseKeyPrefix}{nameHash}", _activeIndexKey],
            [
                _useClientClockFlag,
                CurrentClientNowMs(),
                ttlMs,
                ownerToken.ToString("D"),
                nameHash,
                _setNativeTtlFlag,
            ]))!;

        if ((long)response[0] != 1)
        {
            return new LockAcquireResult(false, 0, DateTimeOffset.MinValue);
        }

        return new LockAcquireResult(
            true,
            (long)response[1],
            DateTimeOffset.FromUnixTimeMilliseconds((long)response[2]));
    }

    public async Task<LockAcquireResult> RenewAsync(
        string name,
        Guid ownerToken,
        long fencingToken,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateName(name);
        KernLockValidation.ValidateTtl(ttl);

        string nameHash = KernLockValidation.ComputeNameHash(name);
        long ttlMs = ToPositiveMilliseconds(ttl);

        RedisResult[] response = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            _renewScript,
            [$"{_leaseKeyPrefix}{nameHash}", _activeIndexKey],
            [
                _useClientClockFlag,
                CurrentClientNowMs(),
                ttlMs,
                ownerToken.ToString("D"),
                fencingToken,
                nameHash,
                _setNativeTtlFlag,
            ]))!;

        if ((long)response[0] != 1)
        {
            return new LockAcquireResult(false, 0, DateTimeOffset.MinValue);
        }

        return new LockAcquireResult(
            true,
            (long)response[1],
            DateTimeOffset.FromUnixTimeMilliseconds((long)response[2]));
    }

    public async Task<bool> ReleaseAsync(
        string name,
        Guid ownerToken,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateName(name);

        string nameHash = KernLockValidation.ComputeNameHash(name);

        long released = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _releaseScript,
            [$"{_leaseKeyPrefix}{nameHash}", _activeIndexKey],
            [
                _useClientClockFlag,
                CurrentClientNowMs(),
                ownerToken.ToString("D"),
                fencingToken,
                nameHash,
            ]);

        return released == 1;
    }

    public async Task<bool> ForceReleaseAsync(string name, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateName(name);

        string nameHash = KernLockValidation.ComputeNameHash(name);

        long released = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _forceReleaseScript,
            [$"{_leaseKeyPrefix}{nameHash}", _activeIndexKey],
            [_useClientClockFlag, CurrentClientNowMs(), nameHash]);

        return released == 1;
    }

    public async Task<IReadOnlyList<LockSummary>> ListActiveAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernLockValidation.ValidateLimit(limit);

        RedisResult[] rows = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            _listActiveScript,
            [_activeIndexKey],
            [_useClientClockFlag, CurrentClientNowMs(), _leaseKeyPrefix]))!;

        List<LockSummary> summaries = new(rows.Length);
        foreach (RedisResult row in rows)
        {
            RedisResult[] fields = (RedisResult[])row!;
            summaries.Add(new LockSummary(
                (string)fields[0]!,
                Guid.Parse((string)fields[1]!),
                (long)fields[2],
                DateTimeOffset.FromUnixTimeMilliseconds((long)fields[3]),
                DateTimeOffset.FromUnixTimeMilliseconds((long)fields[4])));
        }

        return
        [
            .. summaries
                .OrderByDescending(static s => s.ExpiresAt)
                .ThenByDescending(static s => s.FencingToken)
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

    private static long ToPositiveMilliseconds(TimeSpan ttl)
    {
        double rawMs = Math.Ceiling(ttl.TotalMilliseconds);
        return rawMs <= 1d
            ? 1L
            : rawMs >= long.MaxValue ? long.MaxValue : (long)rawMs;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
