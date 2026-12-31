using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Kern.Jobs;
using StackExchange.Redis;

namespace Kern.Redis.Drivers;

/// <summary>
/// Multi-node <see cref="IQueueDriver"/> backed by atomic Redis Lua scripts using Redis server <c>TIME</c>
/// (or an injected <see cref="TimeProvider"/> test hook), fenced lease tokens, and SHA-256 hashed deduplication keys.
/// </summary>
public sealed class RedisQueueDriver : IQueueDriver, IAsyncDisposable, IDisposable
{
    private const int _maxDeduplicationKeyLength = 256;
    private const int _reapBatchSize = 500;

    private readonly IConnectionMultiplexer _connection;
    private readonly bool _ownsConnection;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly RedisValue _useClientClockFlag;
    private readonly RedisKey _seqKey;
    private readonly RedisKey _failedSeqKey;
    private readonly RedisKey _globalReservedKey;
    private readonly RedisKey _failedIndexKey;
    private readonly string _jobKeyPrefix;
    private readonly string _failedKeyPrefix;
    private readonly string _queuePrefix;
    private int _disposed;

    public RedisQueueDriver(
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

    public RedisQueueDriver(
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

        string ns = $"{{{keyPrefix}:jobs}}";
        _seqKey = $"{ns}:seq";
        _failedSeqKey = $"{ns}:fseq";
        _globalReservedKey = $"{ns}:reserved";
        _failedIndexKey = $"{ns}:failed:idx";
        _jobKeyPrefix = $"{ns}:j:";
        _failedKeyPrefix = $"{ns}:f:";
        _queuePrefix = $"{ns}:q:";
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<QueueEnqueueResult> PushAsync(QueueEnqueueItem item, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ValidateEnqueueItem(item);
        cancellationToken.ThrowIfCancellationRequested();

        return await PushCoreAsync(_connection.GetDatabase(), item);
    }

    public async Task<int> PushBulkAsync(IReadOnlyList<QueueEnqueueItem> items, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();

        if (items.Count == 0)
        {
            return 0;
        }

        for (int i = 0; i < items.Count; i++)
        {
            ValidateEnqueueItem(items[i]);
        }

        IDatabase database = _connection.GetDatabase();
        int enqueued = 0;
        for (int i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            QueueEnqueueResult result = await PushCoreAsync(database, items[i]);
            if (result.Enqueued)
            {
                enqueued++;
            }
        }

        return enqueued;
    }

    public async Task<long?> FindByDeduplicationKeyAsync(
        string queue,
        string deduplicationKey,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ValidateKey(deduplicationKey, nameof(deduplicationKey));
        cancellationToken.ThrowIfCancellationRequested();

        string dedupHash = ComputeKeyHash(deduplicationKey);
        RedisValue value = await _connection.GetDatabase().HashGetAsync(DedupKey(queue), dedupHash);
        return value.HasValue && long.TryParse(value.ToString(), CultureInfo.InvariantCulture, out long jobId)
            ? jobId
            : null;
    }

    public async Task<IReadOnlyList<ReservedJob>> ReserveBatchAsync(
        string queue,
        int batchSize,
        TimeSpan lease,
        string workerId,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        if (batchSize <= 0)
        {
            return [];
        }

        RedisValue[] args = new RedisValue[6 + batchSize];
        args[0] = _jobKeyPrefix;
        args[1] = batchSize;
        args[2] = ToPositiveMs(lease);
        args[3] = workerId;
        args[4] = _useClientClockFlag;
        args[5] = CurrentClientNowMs();
        for (int i = 0; i < batchSize; i++)
        {
            args[6 + i] = Guid.NewGuid().ToString("D");
        }

        RedisResult[] rows = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.ReserveBatch,
            [ReadyKey(queue), _globalReservedKey, QueueReservedKey(queue)],
            args))!;

        List<ReservedJob> reserved = new(rows.Length);
        foreach (RedisResult row in rows)
        {
            RedisResult[] fields = (RedisResult[])row!;
            reserved.Add(new ReservedJob(
                long.Parse((string)fields[0]!, CultureInfo.InvariantCulture),
                (string)fields[1]!,
                (string)fields[2]!,
                (string)fields[3]!,
                int.Parse((string)fields[4]!, CultureInfo.InvariantCulture),
                int.Parse((string)fields[5]!, CultureInfo.InvariantCulture),
                Guid.ParseExact((string)fields[6]!, "D"),
                DateTimeOffset.FromUnixTimeMilliseconds(long.Parse((string)fields[7]!, CultureInfo.InvariantCulture))));
        }

        return reserved;
    }

    public async Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        IDatabase database = _connection.GetDatabase();
        long totalReaped = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RedisResult[] pair = (RedisResult[])(await database.ScriptEvaluateAsync(
                RedisQueueLuaScripts.ReapExpired,
                [_globalReservedKey],
                [_jobKeyPrefix, _queuePrefix, _useClientClockFlag, CurrentClientNowMs(), _reapBatchSize]))!;

            long scanned = (long)pair[0];
            totalReaped += (long)pair[1];
            if (scanned < _reapBatchSize)
            {
                break;
            }
        }

        return checked((int)totalReaped);
    }

    public async Task<bool> RenewLeaseAsync(
        long jobId,
        Guid leaseToken,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        long updated = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.RenewLease,
            [JobKey(jobId), _globalReservedKey],
            [FormatPaddedId(jobId), leaseToken.ToString("D"), ToPositiveMs(lease), _useClientClockFlag, CurrentClientNowMs()]);

        return updated == 1;
    }

    public async Task<bool> AckAsync(long jobId, Guid leaseToken, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        long acked = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.Ack,
            [JobKey(jobId), _globalReservedKey],
            [FormatPaddedId(jobId), leaseToken.ToString("D"), _queuePrefix]);

        return acked == 1;
    }

    public async Task<bool> ReleaseAsync(
        long jobId,
        Guid leaseToken,
        TimeSpan delay,
        CancellationToken cancellationToken,
        bool preserveAttempt = false)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        long released = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.Release,
            [JobKey(jobId), _globalReservedKey],
            [
                FormatPaddedId(jobId),
                leaseToken.ToString("D"),
                ToNonNegativeMs(delay),
                preserveAttempt ? 1 : 0,
                _queuePrefix,
                _useClientClockFlag,
                CurrentClientNowMs(),
            ]);

        return released == 1;
    }

    public async Task<bool> FailAsync(
        long jobId,
        Guid leaseToken,
        string exceptionType,
        string exceptionMessage,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(exceptionType);
        ArgumentNullException.ThrowIfNull(exceptionMessage);
        cancellationToken.ThrowIfCancellationRequested();

        long failed = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.Fail,
            [JobKey(jobId), _globalReservedKey, _failedSeqKey, _failedIndexKey],
            [
                FormatPaddedId(jobId),
                leaseToken.ToString("D"),
                exceptionType,
                exceptionMessage,
                _queuePrefix,
                _failedKeyPrefix,
                _useClientClockFlag,
                CurrentClientNowMs(),
            ]);

        return failed == 1;
    }

    public async Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        cancellationToken.ThrowIfCancellationRequested();

        RedisResult[] counts = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.GetSizes,
            [ReadyKey(queue), QueueReservedKey(queue), QueueFailedKey(queue)],
            [_useClientClockFlag, CurrentClientNowMs()]))!;

        return new QueueSizes(
            queue,
            (long)counts[0],
            (long)counts[1],
            (long)counts[2],
            (long)counts[3]);
    }

    public async Task<IReadOnlyList<FailedJobRecord>> GetFailedAsync(int limit, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();

        RedisResult[] rows = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.GetFailed,
            [_failedIndexKey],
            [_failedKeyPrefix, limit]))!;

        List<FailedJobRecord> failed = new(rows.Length);
        foreach (RedisResult row in rows)
        {
            RedisResult[] fields = (RedisResult[])row!;
            failed.Add(new FailedJobRecord(
                long.Parse((string)fields[0]!, CultureInfo.InvariantCulture),
                (string)fields[1]!,
                (string)fields[2]!,
                (string)fields[3]!,
                (string)fields[4]!,
                (string)fields[5]!,
                int.Parse((string)fields[6]!, CultureInfo.InvariantCulture),
                DateTimeOffset.FromUnixTimeMilliseconds(long.Parse((string)fields[7]!, CultureInfo.InvariantCulture))));
        }

        return failed;
    }

    public async Task<int> RetryFailedAsync(long? failedJobId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (failedJobId is <= 0)
        {
            return 0;
        }

        string targetId = failedJobId.HasValue
            ? failedJobId.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        string paddedId = failedJobId.HasValue
            ? FormatPaddedId(failedJobId.Value)
            : string.Empty;

        long retried = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.RetryFailed,
            [_seqKey, _failedIndexKey],
            [_jobKeyPrefix, _failedKeyPrefix, _queuePrefix, targetId, _useClientClockFlag, CurrentClientNowMs(), paddedId]);

        return checked((int)retried);
    }

    public async Task<int> ForgetFailedAsync(long? failedJobId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (failedJobId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(failedJobId), "Failed job ID must be greater than zero.");
        }

        string targetId = failedJobId.HasValue
            ? failedJobId.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        string paddedId = failedJobId.HasValue
            ? FormatPaddedId(failedJobId.Value)
            : string.Empty;

        long forgotten = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.ForgetFailed,
            [_failedIndexKey],
            [_failedKeyPrefix, _queuePrefix, targetId, paddedId]);

        return checked((int)forgotten);
    }

    public async Task<long> ClearAsync(string queue, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        cancellationToken.ThrowIfCancellationRequested();

        return (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisQueueLuaScripts.ClearQueue,
            [ReadyKey(queue), QueueReservedKey(queue), DedupKey(queue), _globalReservedKey],
            [_jobKeyPrefix]);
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

    private async Task<QueueEnqueueResult> PushCoreAsync(IDatabase database, QueueEnqueueItem item)
    {
        string dedupHash = item.DeduplicationKey is not null ? ComputeKeyHash(item.DeduplicationKey) : string.Empty;
        RedisResult[] response = (RedisResult[])(await database.ScriptEvaluateAsync(
            RedisQueueLuaScripts.Push,
            [_seqKey, ReadyKey(item.Queue), DedupKey(item.Queue)],
            [
                _jobKeyPrefix,
                item.Queue,
                item.JobType,
                item.PayloadJson,
                item.MaxAttempts.ToString(CultureInfo.InvariantCulture),
                ToNonNegativeMs(item.Delay),
                dedupHash,
                item.ReplaceExisting ? 1 : 0,
                _useClientClockFlag,
                CurrentClientNowMs(),
            ]))!;

        bool enqueued = (long)response[0] == 1;
        return enqueued
            ? new QueueEnqueueResult(true, (long)response[1])
            : new QueueEnqueueResult(false, null);
    }

    private RedisKey JobKey(long jobId) =>
        $"{_jobKeyPrefix}{jobId.ToString(CultureInfo.InvariantCulture)}";

    private RedisKey ReadyKey(string queue) => $"{_queuePrefix}{queue}:ready";

    private RedisKey QueueReservedKey(string queue) => $"{_queuePrefix}{queue}:reserved";

    private RedisKey QueueFailedKey(string queue) => $"{_queuePrefix}{queue}:failed";

    private RedisKey DedupKey(string queue) => $"{_queuePrefix}{queue}:dedup";

    private RedisValue CurrentClientNowMs() =>
        _useClientClock ? _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() : 0L;

    private static string FormatPaddedId(long id) =>
        id.ToString("D16", CultureInfo.InvariantCulture);

    private static long ToNonNegativeMs(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return 0L;
        }

        double rawMs = Math.Ceiling(duration.TotalMilliseconds);
        return rawMs >= long.MaxValue ? long.MaxValue : (long)rawMs;
    }

    private static long ToPositiveMs(TimeSpan duration)
    {
        double rawMs = Math.Ceiling(duration.TotalMilliseconds);
        return rawMs <= 1d ? 1L : rawMs >= long.MaxValue ? long.MaxValue : (long)rawMs;
    }

    private static string ComputeKeyHash(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexStringLower(hash);
    }

    private static void ValidateEnqueueItem(QueueEnqueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Queue);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.JobType);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.PayloadJson);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(item.MaxAttempts, 0);

        if (item.DeduplicationKey is not null)
        {
            ValidateKey(item.DeduplicationKey, nameof(item.DeduplicationKey));
        }
    }

    private static void ValidateKey(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{paramName} must not be empty or whitespace when specified.", paramName);
        }

        if (value.Length > _maxDeduplicationKeyLength)
        {
            throw new ArgumentException(
                $"{paramName} length must not exceed {_maxDeduplicationKeyLength} characters.",
                paramName);
        }

        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException(
                    $"{paramName} must not contain control or null characters.",
                    paramName);
            }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
