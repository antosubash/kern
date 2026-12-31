using Kern.Core.Maintenance;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Maintenance;

/// <summary>
/// Multi-node <see cref="IMaintenanceStore"/> backed by a single-row PostgreSQL table
/// (<c>kern_maintenance_state</c>) using authoritative PostgreSQL <c>now()</c> timestamps.
/// </summary>
public sealed class PostgresMaintenanceStore : IMaintenanceStore, IAsyncDisposable, IDisposable
{
    private const string _getStateSql = """
        SELECT is_enabled, retry_after_seconds, message, bypass_secret_hash, pause_queue_workers, updated_at
        FROM kern_maintenance_state
        WHERE id = 1;
        """;

    private const string _enableServerClockSql = """
        INSERT INTO kern_maintenance_state (
            id, is_enabled, retry_after_seconds, message, bypass_secret_hash, pause_queue_workers, updated_at
        )
        VALUES (1, true, @retry, @message, @hash, @pause, now())
        ON CONFLICT (id) DO UPDATE SET
            is_enabled = true,
            retry_after_seconds = EXCLUDED.retry_after_seconds,
            message = EXCLUDED.message,
            bypass_secret_hash = EXCLUDED.bypass_secret_hash,
            pause_queue_workers = EXCLUDED.pause_queue_workers,
            updated_at = now()
        RETURNING updated_at;
        """;

    private const string _enableClientClockSql = """
        INSERT INTO kern_maintenance_state (
            id, is_enabled, retry_after_seconds, message, bypass_secret_hash, pause_queue_workers, updated_at
        )
        VALUES (1, true, @retry, @message, @hash, @pause, @now)
        ON CONFLICT (id) DO UPDATE SET
            is_enabled = true,
            retry_after_seconds = EXCLUDED.retry_after_seconds,
            message = EXCLUDED.message,
            bypass_secret_hash = EXCLUDED.bypass_secret_hash,
            pause_queue_workers = EXCLUDED.pause_queue_workers,
            updated_at = EXCLUDED.updated_at
        RETURNING updated_at;
        """;

    private const string _disableServerClockSql = """
        INSERT INTO kern_maintenance_state (
            id, is_enabled, retry_after_seconds, message, bypass_secret_hash, pause_queue_workers, updated_at
        )
        VALUES (1, false, 60, NULL, NULL, false, now())
        ON CONFLICT (id) DO UPDATE SET
            is_enabled = false,
            retry_after_seconds = 60,
            message = NULL,
            bypass_secret_hash = NULL,
            pause_queue_workers = false,
            updated_at = now()
        RETURNING updated_at;
        """;

    private const string _disableClientClockSql = """
        INSERT INTO kern_maintenance_state (
            id, is_enabled, retry_after_seconds, message, bypass_secret_hash, pause_queue_workers, updated_at
        )
        VALUES (1, false, 60, NULL, NULL, false, @now)
        ON CONFLICT (id) DO UPDATE SET
            is_enabled = false,
            retry_after_seconds = 60,
            message = NULL,
            bypass_secret_hash = NULL,
            pause_queue_workers = false,
            updated_at = EXCLUDED.updated_at
        RETURNING updated_at;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly bool _ownsDataSource;
    private int _disposed;

    public PostgresMaintenanceStore(
        string connectionString,
        TimeProvider timeProvider,
        bool useClientClock = false)
        : this(
            NpgsqlDataSource.Create(ValidateConnectionString(connectionString)),
            timeProvider,
            useClientClock,
            ownsDataSource: true)
    {
    }

    public PostgresMaintenanceStore(
        NpgsqlDataSource dataSource,
        TimeProvider timeProvider,
        bool useClientClock = false,
        bool ownsDataSource = false)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _dataSource = dataSource;
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _ownsDataSource = ownsDataSource;
    }

    public string DriverName => "postgres";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return PostgresMaintenanceSchema.EnsureAsync(_dataSource, cancellationToken);
    }

    public async Task<MaintenanceState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_getStateSql, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return MaintenanceState.Disabled(_timeProvider.GetUtcNow());
        }

        bool isEnabled = await reader.GetFieldValueAsync<bool>(0, cancellationToken);
        int retryAfterSeconds = await reader.GetFieldValueAsync<int>(1, cancellationToken);
        string? message = await reader.IsDBNullAsync(2, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<string>(2, cancellationToken);
        string? bypassSecretHash = await reader.IsDBNullAsync(3, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<string>(3, cancellationToken);
        bool pauseQueueWorkers = await reader.GetFieldValueAsync<bool>(4, cancellationToken);
        DateTimeOffset updatedAt = await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken);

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
        KernMaintenanceValidation.ValidateRetryAfter(retryAfterSeconds);
        string? normalizedMessage = KernMaintenanceValidation.NormalizeAndValidateMessage(message);
        KernMaintenanceValidation.ValidateSecretHash(bypassSecretHash);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        string sql = _useClientClock ? _enableClientClockSql : _enableServerClockSql;
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.Add(new NpgsqlParameter<int>("@retry", retryAfterSeconds));
        command.Parameters.Add(new NpgsqlParameter("@message", NpgsqlDbType.Text)
        {
            Value = normalizedMessage is null ? DBNull.Value : normalizedMessage,
        });
        command.Parameters.Add(new NpgsqlParameter("@hash", NpgsqlDbType.Text)
        {
            Value = bypassSecretHash is null ? DBNull.Value : bypassSecretHash,
        });
        command.Parameters.Add(new NpgsqlParameter<bool>("@pause", pauseQueueWorkers));

        if (_useClientClock)
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("@now", _timeProvider.GetUtcNow()));
        }

        DateTimeOffset updatedAt = await ReadTimestampAsync(command, cancellationToken);
        return new MaintenanceState(
            IsEnabled: true,
            RetryAfterSeconds: retryAfterSeconds,
            Message: normalizedMessage,
            BypassSecretHash: bypassSecretHash,
            PauseQueueWorkers: pauseQueueWorkers,
            UpdatedAt: updatedAt);
    }

    public async Task<MaintenanceState> DisableAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        string sql = _useClientClock ? _disableClientClockSql : _disableServerClockSql;
        await using NpgsqlCommand command = new(sql, connection);
        if (_useClientClock)
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("@now", _timeProvider.GetUtcNow()));
        }

        DateTimeOffset updatedAt = await ReadTimestampAsync(command, cancellationToken);
        return MaintenanceState.Disabled(updatedAt);
    }

    private static async Task<DateTimeOffset> ReadTimestampAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Expected updated_at timestamp from kern_maintenance_state upsert.");
        }

        return await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsDataSource)
        {
            _dataSource.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsDataSource)
        {
            await _dataSource.DisposeAsync();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static string ValidateConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("PostgreSQL connection string cannot be blank.", nameof(connectionString));
        }

        return connectionString;
    }
}
