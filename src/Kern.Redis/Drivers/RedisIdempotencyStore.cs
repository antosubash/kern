using System.Text.Json;
using Kern.Core.Idempotency;
using StackExchange.Redis;

namespace Kern.Redis.Drivers;

/// <summary>
/// Multi-node <see cref="IIdempotencyStore"/> backed by atomic Redis Lua scripts using Redis server
/// <c>TIME</c> (or an injected <see cref="TimeProvider"/> test hook). Keys contain only SHA-256
/// scope hashes under a Cluster-safe hash tag so raw idempotency keys and user IDs never enter
/// Redis keyspace (Rule 14).
/// </summary>
public sealed class RedisIdempotencyStore : IIdempotencyStore, IAsyncDisposable, IDisposable
{
    private const int _pruneBatchSize = 500;

    private const string _tryClaimScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local existing = redis.call('HMGET', KEYS[1], 'rh', 'st', 'ea')
        if existing[1] and existing[2] and existing[3] and tonumber(existing[3]) > nowMs then
            if existing[1] ~= ARGV[4] then
                return { 3 }
            end
            if existing[2] == '0' then
                return { 1 }
            end
            local resp = redis.call('HMGET', KEYS[1], 'sc', 'ct', 'hd', 'bd')
            return { 2, resp[1] or '200', resp[2] or '', resp[3] or '{}', resp[4] or '' }
        end
        local expiresAtMs = nowMs + tonumber(ARGV[3])
        redis.call('DEL', KEYS[1])
        redis.call('HSET', KEYS[1], 'rh', ARGV[4], 'st', '0', 'ot', ARGV[5], 'ea', tostring(expiresAtMs))
        redis.call('ZADD', KEYS[2], expiresAtMs, ARGV[6])
        if ARGV[7] == '1' then
            redis.call('PEXPIREAT', KEYS[1], expiresAtMs + 1000)
        end
        return { 0 }
        """;

    private const string _completeScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local vals = redis.call('HMGET', KEYS[1], 'ot', 'rh', 'st', 'ea')
        if not vals[1] or not vals[2] or not vals[3] or not vals[4] then
            return 0
        end
        if vals[1] ~= ARGV[4] or vals[2] ~= ARGV[5] or vals[3] ~= '0' or tonumber(vals[4]) <= nowMs then
            return 0
        end
        local expiresAtMs = nowMs + tonumber(ARGV[3])
        redis.call('HSET', KEYS[1], 'st', '1', 'sc', ARGV[6], 'ct', ARGV[7], 'hd', ARGV[8], 'bd', ARGV[9], 'ea', tostring(expiresAtMs))
        redis.call('ZADD', KEYS[2], expiresAtMs, ARGV[10])
        if ARGV[11] == '1' then
            redis.call('PEXPIREAT', KEYS[1], expiresAtMs + 1000)
        end
        return 1
        """;

    private const string _releaseScript = """
        local vals = redis.call('HMGET', KEYS[1], 'ot', 'st')
        if not vals[1] or not vals[2] then
            return 0
        end
        if vals[1] ~= ARGV[1] or vals[2] ~= '0' then
            return 0
        end
        redis.call('DEL', KEYS[1])
        redis.call('ZREM', KEYS[2], ARGV[2])
        return 1
        """;

    private const string _pruneExpiredScript = """
        local nowMs
        if ARGV[1] == '1' then
            nowMs = tonumber(ARGV[2])
        else
            local t = redis.call('TIME')
            nowMs = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        end
        local members = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', nowMs, 'LIMIT', 0, tonumber(ARGV[4]))
        local deleted = 0
        for i = 1, #members do
            local member = members[i]
            local entryKey = ARGV[3] .. member
            local ea = redis.call('HGET', entryKey, 'ea')
            if not ea then
                redis.call('ZREM', KEYS[1], member)
            elseif tonumber(ea) <= nowMs then
                redis.call('DEL', entryKey)
                redis.call('ZREM', KEYS[1], member)
                deleted = deleted + 1
            else
                redis.call('ZADD', KEYS[1], tonumber(ea), member)
            end
        end
        return { #members, deleted }
        """;

    private readonly IConnectionMultiplexer _connection;
    private readonly bool _ownsConnection;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly string _entryKeyPrefix;
    private readonly RedisKey _expiryIndexKey;
    private readonly RedisValue _useClientClockFlag;
    private readonly RedisValue _setNativeTtlFlag;
    private int _disposed;

    public RedisIdempotencyStore(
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

    public RedisIdempotencyStore(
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
        string ns = $"{{{keyPrefix}:idem}}";
        _entryKeyPrefix = $"{ns}:entry:";
        _expiryIndexKey = $"{ns}:expiry";
    }

    public string DriverName => "redis";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<IdempotencyClaimResult> TryClaimAsync(
        string scopeHash,
        string requestHash,
        Guid ownerToken,
        TimeSpan inFlightTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateRequestHash(requestHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);
        KernIdempotencyValidation.ValidateInFlightTimeout(inFlightTimeout);

        long timeoutMs = ToPositiveMilliseconds(inFlightTimeout);
        RedisResult[] response = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            _tryClaimScript,
            [$"{_entryKeyPrefix}{scopeHash}", _expiryIndexKey],
            [
                _useClientClockFlag,
                CurrentClientNowMs(),
                timeoutMs,
                requestHash,
                ownerToken.ToString("D"),
                scopeHash,
                _setNativeTtlFlag,
            ]))!;

        long code = (long)response[0];
        return code switch
        {
            0 => IdempotencyClaimResult.Claimed(ownerToken),
            1 => IdempotencyClaimResult.InProgress(),
            2 => BuildCompletedResult(response),
            3 => IdempotencyClaimResult.HashMismatch(),
            _ => throw new InvalidOperationException($"Unexpected Redis idempotency claim code: {code}."),
        };
    }

    public async Task<bool> CompleteAsync(
        string scopeHash,
        Guid ownerToken,
        string requestHash,
        IdempotencyRecord response,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);
        KernIdempotencyValidation.ValidateRequestHash(requestHash);
        ArgumentNullException.ThrowIfNull(response);
        KernIdempotencyValidation.ValidateTtl(ttl);

        IdempotencyRecord sanitized = KernIdempotencyValidation.CloneRecord(response);
        string headersJson = JsonSerializer.Serialize(sanitized.Headers);
        long ttlMs = ToPositiveMilliseconds(ttl);

        long completed = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _completeScript,
            [$"{_entryKeyPrefix}{scopeHash}", _expiryIndexKey],
            [
                _useClientClockFlag,
                CurrentClientNowMs(),
                ttlMs,
                ownerToken.ToString("D"),
                requestHash,
                sanitized.StatusCode,
                sanitized.ContentType ?? string.Empty,
                headersJson,
                sanitized.Body,
                scopeHash,
                _setNativeTtlFlag,
            ]);

        return completed == 1;
    }

    public async Task<bool> ReleaseAsync(
        string scopeHash,
        Guid ownerToken,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);

        long released = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            _releaseScript,
            [$"{_entryKeyPrefix}{scopeHash}", _expiryIndexKey],
            [ownerToken.ToString("D"), scopeHash]);

        return released == 1;
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        int totalDeleted = 0;
        IDatabase database = _connection.GetDatabase();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            RedisResult[] result = (RedisResult[])(await database.ScriptEvaluateAsync(
                _pruneExpiredScript,
                [_expiryIndexKey],
                [_useClientClockFlag, CurrentClientNowMs(), _entryKeyPrefix, _pruneBatchSize]))!;

            long scanned = (long)result[0];
            long deleted = (long)result[1];
            totalDeleted += (int)deleted;

            if (scanned < _pruneBatchSize)
            {
                break;
            }
        }

        return totalDeleted;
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

    private static IdempotencyClaimResult BuildCompletedResult(RedisResult[] response)
    {
        int statusCode = (int)(long)response[1];
        string rawContentType = (string?)response[2] ?? string.Empty;
        string? contentType = rawContentType.Length == 0 ? null : rawContentType;
        string headersJson = (string?)response[3] ?? "{}";
        byte[] body = (byte[]?)response[4] ?? [];

        Dictionary<string, string[]>? parsed = JsonSerializer.Deserialize<Dictionary<string, string[]>>(headersJson);
        Dictionary<string, string[]> safeHeaders = new(StringComparer.OrdinalIgnoreCase);
        if (parsed is not null)
        {
            foreach (KeyValuePair<string, string[]> header in parsed)
            {
                if (KernIdempotencyValidation.IsForbiddenResponseHeader(header.Key))
                {
                    continue;
                }

                safeHeaders[header.Key] = header.Value;
            }
        }

        return IdempotencyClaimResult.Completed(new IdempotencyRecord(statusCode, contentType, safeHeaders, body));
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
