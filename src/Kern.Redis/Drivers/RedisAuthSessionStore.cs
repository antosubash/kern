using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Kern.Auth;
using StackExchange.Redis;

namespace Kern.Redis.Drivers;

/// <summary>
/// Multi-node <see cref="IAuthSessionStore"/> backed by TTL-bound Redis hashes, SHA-256 key-hash
/// lookups, and per-user / global active index sorted sets with atomic Lua scripts.
/// Plaintext session keys are never accepted or persisted.
/// </summary>
public sealed class RedisAuthSessionStore : IAuthSessionStore, IAsyncDisposable, IDisposable
{
    private const int _batchSize = 500;

    private readonly IConnectionMultiplexer _connection;
    private readonly bool _ownsConnection;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly string _sessionKeyPrefix;
    private readonly string _keyHashPrefix;
    private readonly string _userIndexPrefix;
    private readonly RedisKey _activeIndexKey;
    private readonly RedisKey _allIndexKey;
    private readonly RedisKey _revokedSetKey;
    private readonly RedisValue _useClientClockFlag;
    private readonly RedisValue _setNativeTtlFlag;
    private int _disposed;

    public RedisAuthSessionStore(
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

    public RedisAuthSessionStore(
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

        string ns = $"{{{keyPrefix}:auth}}";
        _sessionKeyPrefix = $"{ns}:s:";
        _keyHashPrefix = $"{ns}:k:";
        _userIndexPrefix = $"{ns}:u:";
        _activeIndexKey = $"{ns}:active";
        _allIndexKey = $"{ns}:all";
        _revokedSetKey = $"{ns}:revoked";
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task CreateAsync(
        Guid sessionId,
        string sessionKeyHash,
        string userId,
        byte[] ticketBytes,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSessionId(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ValidateTicketBytes(ticketBytes);

        string sid = sessionId.ToString("D");
        string userHash = ComputeUserHash(userId);
        long expiresAtMs = expiresAt.ToUnixTimeMilliseconds();

        long status = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisAuthSessionScripts.Create,
            [
                $"{_sessionKeyPrefix}{sid}",
                $"{_keyHashPrefix}{sessionKeyHash}",
                _activeIndexKey,
                $"{_userIndexPrefix}{userHash}",
                _allIndexKey,
            ],
            [
                sid,
                sessionKeyHash,
                userId,
                ticketBytes,
                expiresAtMs,
                _useClientClockFlag,
                CurrentClientNowMs(),
                _setNativeTtlFlag,
                userHash,
            ]);

        if (status == -1)
        {
            throw new InvalidOperationException("A session with the same key hash already exists.");
        }

        if (status == -2)
        {
            throw new InvalidOperationException($"A session with ID '{sid}' already exists.");
        }
    }

    public async Task<AuthSessionRecord?> GetActiveByKeyHashAsync(
        string sessionKeyHash,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);

        RedisResult result = await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisAuthSessionScripts.GetActiveByKeyHash,
            [$"{_keyHashPrefix}{sessionKeyHash}"],
            [_sessionKeyPrefix, _useClientClockFlag, CurrentClientNowMs()]);

        if (result.IsNull)
        {
            return null;
        }

        RedisResult[] fields = (RedisResult[])result!;
        return new AuthSessionRecord(
            Guid.Parse((string)fields[0]!),
            (string)fields[1]!,
            (byte[])fields[2]!,
            ParseUnixMs((string)fields[3]!),
            ParseUnixMs((string)fields[4]!),
            ParseUnixMs((string)fields[5]!),
            RevokedAt: null);
    }

    public async Task<bool> RenewByKeyHashAsync(
        string sessionKeyHash,
        byte[] ticketBytes,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);
        ValidateTicketBytes(ticketBytes);

        long renewed = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisAuthSessionScripts.RenewByKeyHash,
            [$"{_keyHashPrefix}{sessionKeyHash}", _activeIndexKey, _allIndexKey],
            [
                _sessionKeyPrefix,
                ticketBytes,
                expiresAt.ToUnixTimeMilliseconds(),
                _useClientClockFlag,
                CurrentClientNowMs(),
                _setNativeTtlFlag,
                _userIndexPrefix,
            ]);

        return renewed == 1;
    }

    public async Task<Guid?> RevokeByKeyHashAsync(
        string sessionKeyHash,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKeyHash);

        RedisResult result = await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisAuthSessionScripts.RevokeByKeyHash,
            [$"{_keyHashPrefix}{sessionKeyHash}", _activeIndexKey, _revokedSetKey],
            [_sessionKeyPrefix, _useClientClockFlag, CurrentClientNowMs(), _userIndexPrefix]);

        return result.IsNull ? null : Guid.Parse((string)result!);
    }

    public async Task<bool> RevokeByIdAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSessionId(sessionId);

        string sid = sessionId.ToString("D");
        long revoked = (long)await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisAuthSessionScripts.RevokeById,
            [$"{_sessionKeyPrefix}{sid}", _activeIndexKey, _revokedSetKey],
            [sid, _useClientClockFlag, CurrentClientNowMs(), _userIndexPrefix]);

        return revoked == 1;
    }

    public async Task<IReadOnlyList<Guid>> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        string userHash = ComputeUserHash(userId);
        RedisResult[] rows = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisAuthSessionScripts.RevokeAllForUser,
            [$"{_userIndexPrefix}{userHash}", _activeIndexKey, _revokedSetKey],
            [_sessionKeyPrefix, _useClientClockFlag, CurrentClientNowMs()]))!;

        List<Guid> revokedIds = new(rows.Length);
        foreach (RedisResult row in rows)
        {
            revokedIds.Add(Guid.Parse((string)row!));
        }

        return revokedIds;
    }

    public async Task<IReadOnlyList<AuthSessionSummary>> ListActiveAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (userId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        RedisKey sourceIndex = userId is null
            ? _activeIndexKey
            : $"{_userIndexPrefix}{ComputeUserHash(userId)}";

        RedisResult[] rows = (RedisResult[])(await _connection.GetDatabase().ScriptEvaluateAsync(
            RedisAuthSessionScripts.ListActive,
            [sourceIndex],
            [_sessionKeyPrefix, _useClientClockFlag, CurrentClientNowMs()]))!;

        List<AuthSessionSummary> summaries = new(rows.Length);
        foreach (RedisResult row in rows)
        {
            RedisResult[] fields = (RedisResult[])row!;
            summaries.Add(new AuthSessionSummary(
                Guid.Parse((string)fields[0]!),
                (string)fields[1]!,
                ParseUnixMs((string)fields[2]!),
                ParseUnixMs((string)fields[3]!),
                ParseUnixMs((string)fields[4]!),
                RevokedAt: null));
        }

        return
        [
            .. summaries
                .OrderByDescending(static s => s.LastSeenAt)
                .ThenBy(static s => s.SessionId)
                .Take(limit),
        ];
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
                RedisAuthSessionScripts.PruneRevokedBatch,
                [_revokedSetKey, _activeIndexKey, _allIndexKey],
                [_sessionKeyPrefix, _keyHashPrefix, _userIndexPrefix, _batchSize]))!;

            long popped = (long)pair[0];
            totalDeleted += (long)pair[1];
            if (popped < _batchSize)
            {
                break;
            }
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RedisResult[] pair = (RedisResult[])(await database.ScriptEvaluateAsync(
                RedisAuthSessionScripts.PruneExpiredBatch,
                [_allIndexKey, _activeIndexKey, _revokedSetKey],
                [
                    _sessionKeyPrefix,
                    _keyHashPrefix,
                    _userIndexPrefix,
                    _useClientClockFlag,
                    CurrentClientNowMs(),
                    _batchSize,
                ]))!;

            long scanned = (long)pair[0];
            totalDeleted += (long)pair[1];
            if (scanned < _batchSize)
            {
                break;
            }
        }

        return checked((int)totalDeleted);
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

    private static DateTimeOffset ParseUnixMs(string value) =>
        DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(value, CultureInfo.InvariantCulture));

    private static string ComputeUserHash(string userId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        return Convert.ToHexStringLower(hash);
    }

    private static void ValidateSessionId(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID cannot be empty.", nameof(sessionId));
        }
    }

    private static void ValidateTicketBytes(byte[] ticketBytes)
    {
        ArgumentNullException.ThrowIfNull(ticketBytes);
        if (ticketBytes.Length == 0)
        {
            throw new ArgumentException("Ticket bytes cannot be empty.", nameof(ticketBytes));
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
