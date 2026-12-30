using System.Diagnostics;
using Kern.Data;
using Microsoft.Extensions.Caching.Distributed;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Cache.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by flags; all values are strictly parameterized.
public sealed class PostgresCacheStore : IKernCacheStore, IAsyncDisposable, IDisposable
{
    private const string _selectDbClockSql = """
        SELECT value, sliding_expiration_ms
        FROM kern_cache_entries
        WHERE key = @key AND (expires_at IS NULL OR expires_at > now());
        """;

    private const string _selectClientClockSql = """
        SELECT value, sliding_expiration_ms
        FROM kern_cache_entries
        WHERE key = @key AND (expires_at IS NULL OR expires_at > @now);
        """;

    private const string _refreshDbClockSql = """
        UPDATE kern_cache_entries
        SET expires_at = LEAST(
                COALESCE(absolute_expiration, now() + (sliding_expiration_ms * interval '1 millisecond')),
                now() + (sliding_expiration_ms * interval '1 millisecond')
            ),
            updated_at = now()
        WHERE key = @key
          AND sliding_expiration_ms IS NOT NULL
          AND (expires_at IS NULL OR expires_at > now());
        """;

    private const string _refreshClientClockSql = """
        UPDATE kern_cache_entries
        SET expires_at = LEAST(
                COALESCE(absolute_expiration, @now + (sliding_expiration_ms * interval '1 millisecond')),
                @now + (sliding_expiration_ms * interval '1 millisecond')
            ),
            updated_at = @now
        WHERE key = @key
          AND sliding_expiration_ms IS NOT NULL
          AND (expires_at IS NULL OR expires_at > @now);
        """;

    private const string _upsertDbClockSql = """
        INSERT INTO kern_cache_entries (key, value, expires_at, sliding_expiration_ms, absolute_expiration, updated_at)
        VALUES (
            @key,
            @value,
            CASE
                WHEN @hasAbsTimestamp THEN
                    CASE
                        WHEN @slidingMs IS NOT NULL THEN LEAST(@absTimestamp, now() + (@slidingMs * interval '1 millisecond'))
                        ELSE @absTimestamp
                    END
                WHEN @hasAbsInterval THEN
                    CASE
                        WHEN @slidingMs IS NOT NULL THEN LEAST(now() + @absInterval, now() + (@slidingMs * interval '1 millisecond'))
                        ELSE now() + @absInterval
                    END
                WHEN @slidingMs IS NOT NULL THEN now() + (@slidingMs * interval '1 millisecond')
                ELSE now() + @defaultInterval
            END,
            @slidingMs,
            CASE
                WHEN @hasAbsTimestamp THEN @absTimestamp
                WHEN @hasAbsInterval THEN now() + @absInterval
                WHEN @slidingMs IS NOT NULL THEN NULL
                ELSE now() + @defaultInterval
            END,
            now()
        )
        ON CONFLICT (key) DO UPDATE SET
            value = EXCLUDED.value,
            expires_at = EXCLUDED.expires_at,
            sliding_expiration_ms = EXCLUDED.sliding_expiration_ms,
            absolute_expiration = EXCLUDED.absolute_expiration,
            updated_at = EXCLUDED.updated_at;
        """;

    private const string _upsertClientClockSql = """
        INSERT INTO kern_cache_entries (key, value, expires_at, sliding_expiration_ms, absolute_expiration, updated_at)
        VALUES (@key, @value, @expiresAt, @slidingMs, @absoluteAt, @now)
        ON CONFLICT (key) DO UPDATE SET
            value = EXCLUDED.value,
            expires_at = EXCLUDED.expires_at,
            sliding_expiration_ms = EXCLUDED.sliding_expiration_ms,
            absolute_expiration = EXCLUDED.absolute_expiration,
            updated_at = EXCLUDED.updated_at;
        """;

    private const string _removeSql = "DELETE FROM kern_cache_entries WHERE key = @key;";

    private const string _pruneAllDbClockSql = """
        DELETE FROM kern_cache_entries
        WHERE expires_at IS NOT NULL AND expires_at <= now();
        """;

    private const string _pruneAllClientClockSql = """
        DELETE FROM kern_cache_entries
        WHERE expires_at IS NOT NULL AND expires_at <= @now;
        """;

    private const string _prunePrefixDbClockSql = """
        DELETE FROM kern_cache_entries
        WHERE key LIKE @prefix ESCAPE '\'
          AND expires_at IS NOT NULL AND expires_at <= now();
        """;

    private const string _prunePrefixClientClockSql = """
        DELETE FROM kern_cache_entries
        WHERE key LIKE @prefix ESCAPE '\'
          AND expires_at IS NOT NULL AND expires_at <= @now;
        """;

    private const string _clearAllSql = "DELETE FROM kern_cache_entries;";

    private const string _clearPrefixSql = """
        DELETE FROM kern_cache_entries
        WHERE key LIKE @prefix ESCAPE '\';
        """;

    private const string _countActiveAllDbClockSql = """
        SELECT COUNT(*)
        FROM kern_cache_entries
        WHERE expires_at IS NULL OR expires_at > now();
        """;

    private const string _countActiveAllClientClockSql = """
        SELECT COUNT(*)
        FROM kern_cache_entries
        WHERE expires_at IS NULL OR expires_at > @now;
        """;

    private const string _countActivePrefixDbClockSql = """
        SELECT COUNT(*)
        FROM kern_cache_entries
        WHERE key LIKE @prefix ESCAPE '\'
          AND (expires_at IS NULL OR expires_at > now());
        """;

    private const string _countActivePrefixClientClockSql = """
        SELECT COUNT(*)
        FROM kern_cache_entries
        WHERE key LIKE @prefix ESCAPE '\'
          AND (expires_at IS NULL OR expires_at > @now);
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly KernCacheOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly string? _prefixLikePattern;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresCacheStore(
        string connectionString,
        KernCacheOptions options,
        TimeProvider timeProvider,
        bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string must not be null, empty, or whitespace.", nameof(connectionString));
        }

        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _options = options;
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _prefixLikePattern = string.IsNullOrEmpty(options.KeyPrefix)
            ? null
            : $"{KernCacheValidator.EscapeLikePattern($"{options.KeyPrefix}:")}%";
    }

    public string DriverName => "postgres";

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);
    }

    public byte[]? Get(string key)
    {
        ThrowIfDisposed();
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("get");

        EnsureInitialized();

        using NpgsqlConnection connection = _dataSource.OpenConnection();
        byte[]? value;
        bool hasSliding;

        using (NpgsqlCommand selectCommand = ClockedCommand(
            connection,
            _selectDbClockSql,
            _selectClientClockSql,
            ("key", NpgsqlDbType.Text, fullKey)))
        {
            using NpgsqlDataReader reader = selectCommand.ExecuteReader();
            if (!reader.Read())
            {
                KernCacheValidator.CompleteCacheActivity(activity, "get", "miss");
                return null;
            }

            value = reader.GetFieldValue<byte[]>(0);
            hasSliding = !reader.IsDBNull(1);
        }

        if (hasSliding)
        {
            using NpgsqlCommand refreshCommand = ClockedCommand(
                connection,
                _refreshDbClockSql,
                _refreshClientClockSql,
                ("key", NpgsqlDbType.Text, fullKey));
            refreshCommand.ExecuteNonQuery();
        }

        KernCacheValidator.CompleteCacheActivity(activity, "get", "hit");
        return value;
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        ThrowIfDisposed();
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("get");

        await EnsureInitializedAsync(token);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(token);
        byte[]? value;
        bool hasSliding;

        await using (NpgsqlCommand selectCommand = ClockedCommand(
            connection,
            _selectDbClockSql,
            _selectClientClockSql,
            ("key", NpgsqlDbType.Text, fullKey)))
        {
            await using NpgsqlDataReader reader = await selectCommand.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
            {
                KernCacheValidator.CompleteCacheActivity(activity, "get", "miss");
                return null;
            }

            value = await reader.GetFieldValueAsync<byte[]>(0, token);
            hasSliding = !await reader.IsDBNullAsync(1, token);
        }

        if (hasSliding)
        {
            await using NpgsqlCommand refreshCommand = ClockedCommand(
                connection,
                _refreshDbClockSql,
                _refreshClientClockSql,
                ("key", NpgsqlDbType.Text, fullKey));
            await refreshCommand.ExecuteNonQueryAsync(token);
        }

        KernCacheValidator.CompleteCacheActivity(activity, "get", "hit");
        return value;
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        ThrowIfDisposed();
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        KernCacheValidator.ValidatePayloadSize(value, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("set");

        EnsureInitialized();

        using NpgsqlConnection connection = _dataSource.OpenConnection();
        using NpgsqlCommand command = BuildSetCommand(connection, fullKey, value, options);
        command.ExecuteNonQuery();

        KernCacheValidator.CompleteCacheActivity(activity, "set", "ok");
    }

    public async Task SetAsync(
        string key,
        byte[] value,
        DistributedCacheEntryOptions options,
        CancellationToken token = default)
    {
        ThrowIfDisposed();
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        KernCacheValidator.ValidatePayloadSize(value, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("set");

        await EnsureInitializedAsync(token);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(token);
        await using NpgsqlCommand command = BuildSetCommand(connection, fullKey, value, options);
        await command.ExecuteNonQueryAsync(token);

        KernCacheValidator.CompleteCacheActivity(activity, "set", "ok");
    }

    public void Refresh(string key)
    {
        ThrowIfDisposed();
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("refresh");

        EnsureInitialized();

        using NpgsqlConnection connection = _dataSource.OpenConnection();
        using NpgsqlCommand command = ClockedCommand(
            connection,
            _refreshDbClockSql,
            _refreshClientClockSql,
            ("key", NpgsqlDbType.Text, fullKey));

        int affected = command.ExecuteNonQuery();
        KernCacheValidator.CompleteCacheActivity(activity, "refresh", affected > 0 ? "hit" : "miss");
    }

    public async Task RefreshAsync(string key, CancellationToken token = default)
    {
        ThrowIfDisposed();
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("refresh");

        await EnsureInitializedAsync(token);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(token);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _refreshDbClockSql,
            _refreshClientClockSql,
            ("key", NpgsqlDbType.Text, fullKey));

        int affected = await command.ExecuteNonQueryAsync(token);
        KernCacheValidator.CompleteCacheActivity(activity, "refresh", affected > 0 ? "hit" : "miss");
    }

    public void Remove(string key)
    {
        ThrowIfDisposed();
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("remove");

        EnsureInitialized();

        using NpgsqlConnection connection = _dataSource.OpenConnection();
        using NpgsqlCommand command = CreateCommand(
            connection,
            _removeSql,
            ("key", NpgsqlDbType.Text, fullKey));

        int affected = command.ExecuteNonQuery();
        KernCacheValidator.CompleteCacheActivity(activity, "remove", affected > 0 ? "hit" : "miss");
    }

    public async Task RemoveAsync(string key, CancellationToken token = default)
    {
        ThrowIfDisposed();
        string fullKey = KernCacheValidator.NormalizeAndPrefixKey(key, _options);
        using Activity? activity = KernCacheValidator.StartCacheActivity("remove");

        await EnsureInitializedAsync(token);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(token);
        await using NpgsqlCommand command = CreateCommand(
            connection,
            _removeSql,
            ("key", NpgsqlDbType.Text, fullKey));

        int affected = await command.ExecuteNonQueryAsync(token);
        KernCacheValidator.CompleteCacheActivity(activity, "remove", affected > 0 ? "hit" : "miss");
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using Activity? activity = KernCacheValidator.StartCacheActivity("prune");

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = _prefixLikePattern is null
            ? ClockedCommand(connection, _pruneAllDbClockSql, _pruneAllClientClockSql)
            : ClockedCommand(
                connection,
                _prunePrefixDbClockSql,
                _prunePrefixClientClockSql,
                ("prefix", NpgsqlDbType.Text, _prefixLikePattern));

        int deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        KernCacheValidator.CompleteCacheActivity(activity, "prune", "ok");
        return deleted;
    }

    public async Task<int> ClearAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using Activity? activity = KernCacheValidator.StartCacheActivity("clear");

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = _prefixLikePattern is null
            ? CreateCommand(connection, _clearAllSql)
            : CreateCommand(
                connection,
                _clearPrefixSql,
                ("prefix", NpgsqlDbType.Text, _prefixLikePattern));

        int deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        KernCacheValidator.CompleteCacheActivity(activity, "clear", "ok");
        return deleted;
    }

    public async Task<long> CountActiveAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using Activity? activity = KernCacheValidator.StartCacheActivity("count");

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = _prefixLikePattern is null
            ? ClockedCommand(connection, _countActiveAllDbClockSql, _countActiveAllClientClockSql)
            : ClockedCommand(
                connection,
                _countActivePrefixDbClockSql,
                _countActivePrefixClientClockSql,
                ("prefix", NpgsqlDbType.Text, _prefixLikePattern));

        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        long count = scalar is long value ? value : 0L;
        KernCacheValidator.CompleteCacheActivity(activity, "count", "ok");
        return count;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _dataSource.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _dataSource.DisposeAsync();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_schemaEnsured)
        {
            return;
        }

        await PostgresCacheSchema.EnsureAsync(_dataSource, cancellationToken);
        _schemaEnsured = true;
    }

    private void EnsureInitialized()
    {
        if (_schemaEnsured)
        {
            return;
        }

        PostgresCacheSchema.Ensure(_dataSource);
        _schemaEnsured = true;
    }

    private NpgsqlCommand BuildSetCommand(
        NpgsqlConnection connection,
        string fullKey,
        byte[] value,
        DistributedCacheEntryOptions? entryOptions)
    {
        if (_useClientClock)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();
            (DateTimeOffset? expiresAt, long? slidingMs, DateTimeOffset? absoluteExpiration) =
                KernCacheValidator.ComputeExpiration(entryOptions, now, _options);

            return CreateCommand(
                connection,
                _upsertClientClockSql,
                ("key", NpgsqlDbType.Text, fullKey),
                ("value", NpgsqlDbType.Bytea, value),
                ("expiresAt", NpgsqlDbType.TimestampTz, expiresAt is null ? DBNull.Value : expiresAt.Value),
                ("slidingMs", NpgsqlDbType.Bigint, slidingMs is null ? DBNull.Value : slidingMs.Value),
                ("absoluteAt", NpgsqlDbType.TimestampTz, absoluteExpiration is null ? DBNull.Value : absoluteExpiration.Value),
                ("now", NpgsqlDbType.TimestampTz, now));
        }

        long? dbSlidingMs = null;
        if (entryOptions?.SlidingExpiration is { } sliding)
        {
            if (sliding <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(entryOptions), "SlidingExpiration must be greater than zero.");
            }

            dbSlidingMs = KernCacheValidator.ToPositiveMillisecondsCeil(sliding);
        }

        bool hasAbsTimestamp = entryOptions?.AbsoluteExpiration is not null;
        bool hasAbsInterval = !hasAbsTimestamp && entryOptions?.AbsoluteExpirationRelativeToNow is not null;

        object absTimestampParam = hasAbsTimestamp
            ? entryOptions!.AbsoluteExpiration!.Value.ToUniversalTime()
            : DBNull.Value;
        object absIntervalParam = hasAbsInterval
            ? entryOptions!.AbsoluteExpirationRelativeToNow!.Value
            : DBNull.Value;

        return CreateCommand(
            connection,
            _upsertDbClockSql,
            ("key", NpgsqlDbType.Text, fullKey),
            ("value", NpgsqlDbType.Bytea, value),
            ("hasAbsTimestamp", NpgsqlDbType.Boolean, hasAbsTimestamp),
            ("absTimestamp", NpgsqlDbType.TimestampTz, absTimestampParam),
            ("hasAbsInterval", NpgsqlDbType.Boolean, hasAbsInterval),
            ("absInterval", NpgsqlDbType.Interval, absIntervalParam),
            ("slidingMs", NpgsqlDbType.Bigint, dbSlidingMs is null ? DBNull.Value : dbSlidingMs.Value),
            ("defaultInterval", NpgsqlDbType.Interval, _options.DefaultExpiration));
    }

    private NpgsqlCommand ClockedCommand(
        NpgsqlConnection connection,
        string dbClockSql,
        string clientClockSql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = CreateCommand(connection, _useClientClock ? clientClockSql : dbClockSql, parameters);
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        return command;
    }

    private static NpgsqlCommand CreateCommand(
        NpgsqlConnection connection,
        string sql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = new(sql, connection);
        try
        {
            foreach ((string name, NpgsqlDbType type, object value) in parameters)
            {
                command.Parameters.Add(name, type).Value = value;
            }

            return command;
        }
        catch
        {
            command.Dispose();
            throw;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
