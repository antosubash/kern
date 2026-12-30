using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.RateLimiting.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by flags; all values are strictly parameterized.
public sealed class PostgresRateLimitStore : IRateLimitStore, IAsyncDisposable, IDisposable
{
    private const int _maxListLimit = 1000;

    private const string _tryAcquireDbClockSql = """
        WITH params AS (
            SELECT
                now() AS server_now,
                to_timestamp(floor((extract(epoch FROM now()) * 1000.0) / @windowMs) * @windowMs / 1000.0) AS win_start,
                to_timestamp((floor((extract(epoch FROM now()) * 1000.0) / @windowMs) + 1.0) * @windowMs / 1000.0) AS win_end
        ),
        upserted AS (
            INSERT INTO kern_rate_limits (partition_key, window_start, window_end, hit_count)
            SELECT @partitionKey, params.win_start, params.win_end, @permitCount
            FROM params
            WHERE @permitCount <= @permitLimit
            ON CONFLICT (partition_key, window_start) DO UPDATE
            SET hit_count = kern_rate_limits.hit_count + @permitCount
            WHERE kern_rate_limits.hit_count <= @permitLimit - @permitCount
            RETURNING hit_count
        )
        SELECT
            (u.hit_count IS NOT NULL) AS acquired,
            COALESCE(u.hit_count, existing.hit_count, 0) AS current_count,
            params.win_end,
            params.server_now
        FROM params
        LEFT JOIN upserted u ON TRUE
        LEFT JOIN kern_rate_limits existing
            ON existing.partition_key = @partitionKey
           AND existing.window_start = params.win_start;
        """;

    private const string _tryAcquireClientClockSql = """
        WITH params AS (
            SELECT
                @now AS server_now,
                to_timestamp(floor((extract(epoch FROM @now) * 1000.0) / @windowMs) * @windowMs / 1000.0) AS win_start,
                to_timestamp((floor((extract(epoch FROM @now) * 1000.0) / @windowMs) + 1.0) * @windowMs / 1000.0) AS win_end
        ),
        upserted AS (
            INSERT INTO kern_rate_limits (partition_key, window_start, window_end, hit_count)
            SELECT @partitionKey, params.win_start, params.win_end, @permitCount
            FROM params
            WHERE @permitCount <= @permitLimit
            ON CONFLICT (partition_key, window_start) DO UPDATE
            SET hit_count = kern_rate_limits.hit_count + @permitCount
            WHERE kern_rate_limits.hit_count <= @permitLimit - @permitCount
            RETURNING hit_count
        )
        SELECT
            (u.hit_count IS NOT NULL) AS acquired,
            COALESCE(u.hit_count, existing.hit_count, 0) AS current_count,
            params.win_end,
            params.server_now
        FROM params
        LEFT JOIN upserted u ON TRUE
        LEFT JOIN kern_rate_limits existing
            ON existing.partition_key = @partitionKey
           AND existing.window_start = params.win_start;
        """;

    private const string _pruneExpiredDbClockSql = """
        DELETE FROM kern_rate_limits
        WHERE window_end <= now();
        """;

    private const string _pruneExpiredClientClockSql = """
        DELETE FROM kern_rate_limits
        WHERE window_end <= @now;
        """;

    private const string _resetPartitionSql = """
        DELETE FROM kern_rate_limits
        WHERE partition_key = @partitionKey;
        """;

    private const string _listActiveDbClockSql = """
        SELECT partition_key, hit_count, window_start, window_end
        FROM kern_rate_limits
        WHERE window_end > now()
        ORDER BY hit_count DESC, window_end DESC
        LIMIT @limit;
        """;

    private const string _listActiveClientClockSql = """
        SELECT partition_key, hit_count, window_start, window_end
        FROM kern_rate_limits
        WHERE window_end > @now
        ORDER BY hit_count DESC, window_end DESC
        LIMIT @limit;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresRateLimitStore(
        string connectionString,
        TimeProvider timeProvider,
        bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string must not be null, empty, or whitespace.", nameof(connectionString));
        }

        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
    }

    public string DriverName => "postgres";

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);
    }

    public async Task<RateLimitAcquireResult> TryAcquireFixedWindowAsync(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int permitCount = 1,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernRateLimitingValidator.ValidateAcquireArguments(partitionKey, permitLimit, window, permitCount);

        await EnsureInitializedAsync(cancellationToken);

        long windowMs = Math.Max(1L, (long)Math.Ceiling(window.TotalMilliseconds));

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _tryAcquireDbClockSql,
            _tryAcquireClientClockSql,
            ("partitionKey", NpgsqlDbType.Text, partitionKey),
            ("permitLimit", NpgsqlDbType.Integer, permitLimit),
            ("permitCount", NpgsqlDbType.Integer, permitCount),
            ("windowMs", NpgsqlDbType.Bigint, windowMs));

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Rate limit acquire query returned no rows.");
        }

        bool acquired = reader.GetBoolean(0);
        int currentCount = reader.GetInt32(1);
        DateTimeOffset windowEnd = (await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken)).ToUniversalTime();
        DateTimeOffset serverNow = (await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken)).ToUniversalTime();
        TimeSpan retryAfter = !acquired && windowEnd > serverNow
            ? windowEnd - serverNow
            : TimeSpan.Zero;

        return new RateLimitAcquireResult(acquired, currentCount, permitLimit, windowEnd, retryAfter);
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _pruneExpiredDbClockSql,
            _pruneExpiredClientClockSql);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> ResetPartitionAsync(string partitionKey, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernRateLimitingValidator.ValidatePartitionKey(partitionKey);

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = CreateCommand(
            connection,
            _resetPartitionSql,
            ("partitionKey", NpgsqlDbType.Text, partitionKey));

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<RateLimitBucketSummary>> ListActiveAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, _maxListLimit);

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection,
            _listActiveDbClockSql,
            _listActiveClientClockSql,
            ("limit", NpgsqlDbType.Integer, limit));

        List<RateLimitBucketSummary> results = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new RateLimitBucketSummary(
                reader.GetString(0),
                reader.GetInt32(1),
                (await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken)).ToUniversalTime(),
                (await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken)).ToUniversalTime()));
        }

        return results;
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

        await PostgresRateLimitSchema.EnsureAsync(_dataSource, cancellationToken);
        _schemaEnsured = true;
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
