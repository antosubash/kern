using System.Data.Common;
using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Jobs.Drivers;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresQueueDriver : IQueueDriver, IAsyncDisposable
{
    private const string _pushDbClockSql =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "VALUES (@queue, @jobType, @payload, @maxAttempts, now() + make_interval(secs => @delaySeconds), @dedupKey, now()) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING RETURNING id;";

    private const string _pushClientClockSql =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "VALUES (@queue, @jobType, @payload, @maxAttempts, @now + make_interval(secs => @delaySeconds), @dedupKey, @now) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING RETURNING id;";

    private const string _pushBulkDbClockSql =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "SELECT q, jt, p, ma, now() + make_interval(secs => d), dk, now() " +
        "FROM unnest(@queues, @jobTypes, @payloads, @maxAttempts, @delaysSeconds, @dedupKeys) AS t(q, jt, p, ma, d, dk) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING;";

    private const string _pushBulkClientClockSql =
        "INSERT INTO kern_jobs (queue, job_type, payload, max_attempts, available_at, deduplication_key, created_at) " +
        "SELECT q, jt, p, ma, @now + make_interval(secs => d), dk, @now " +
        "FROM unnest(@queues, @jobTypes, @payloads, @maxAttempts, @delaysSeconds, @dedupKeys) AS t(q, jt, p, ma, d, dk) " +
        "ON CONFLICT (queue, deduplication_key) WHERE deduplication_key IS NOT NULL DO NOTHING;";

    private const string _reserveBatchDbClockSql =
        "WITH next_jobs AS (" +
        "SELECT id FROM kern_jobs " +
        "WHERE queue = @queue AND reserved_until IS NULL AND available_at <= now() " +
        "ORDER BY available_at, id FOR UPDATE SKIP LOCKED LIMIT @batchSize) " +
        "UPDATE kern_jobs AS j " +
        "SET reserved_until = now() + make_interval(secs => @leaseSeconds), " +
        "reserved_by = @workerId, lease_token = gen_random_uuid(), attempts = j.attempts + 1 " +
        "FROM next_jobs WHERE j.id = next_jobs.id " +
        "RETURNING j.id, j.queue, j.job_type, j.payload::text, j.attempts, j.max_attempts, j.lease_token, j.reserved_until;";

    private const string _reserveBatchClientClockSql =
        "WITH next_jobs AS (" +
        "SELECT id FROM kern_jobs " +
        "WHERE queue = @queue AND reserved_until IS NULL AND available_at <= @now " +
        "ORDER BY available_at, id FOR UPDATE SKIP LOCKED LIMIT @batchSize) " +
        "UPDATE kern_jobs AS j " +
        "SET reserved_until = @now + make_interval(secs => @leaseSeconds), " +
        "reserved_by = @workerId, lease_token = gen_random_uuid(), attempts = j.attempts + 1 " +
        "FROM next_jobs WHERE j.id = next_jobs.id " +
        "RETURNING j.id, j.queue, j.job_type, j.payload::text, j.attempts, j.max_attempts, j.lease_token, j.reserved_until;";

    private const string _reapExpiredDbClockSql =
        "UPDATE kern_jobs SET reserved_until = NULL, reserved_by = NULL, lease_token = NULL " +
        "WHERE reserved_until IS NOT NULL AND reserved_until <= now();";

    private const string _reapExpiredClientClockSql =
        "UPDATE kern_jobs SET reserved_until = NULL, reserved_by = NULL, lease_token = NULL " +
        "WHERE reserved_until IS NOT NULL AND reserved_until <= @now;";

    private const string _renewLeaseDbClockSql =
        "UPDATE kern_jobs SET reserved_until = now() + make_interval(secs => @leaseSeconds) " +
        "WHERE id = @id AND lease_token = @leaseToken;";

    private const string _renewLeaseClientClockSql =
        "UPDATE kern_jobs SET reserved_until = @now + make_interval(secs => @leaseSeconds) " +
        "WHERE id = @id AND lease_token = @leaseToken;";

    private const string _ackSql =
        "DELETE FROM kern_jobs WHERE id = @id AND lease_token = @leaseToken;";

    private const string _releaseDbClockSql =
        "UPDATE kern_jobs SET reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "available_at = now() + make_interval(secs => @delaySeconds) " +
        "WHERE id = @id AND lease_token = @leaseToken;";

    private const string _releaseClientClockSql =
        "UPDATE kern_jobs SET reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "available_at = @now + make_interval(secs => @delaySeconds) " +
        "WHERE id = @id AND lease_token = @leaseToken;";

    private const string _deleteForFailSql =
        "DELETE FROM kern_jobs WHERE id = @id AND lease_token = @leaseToken " +
        "RETURNING queue, job_type, payload::text, attempts;";

    private const string _insertFailedDbClockSql =
        "INSERT INTO kern_failed_jobs (queue, job_type, payload, exception_type, exception_message, attempts, failed_at) " +
        "VALUES (@queue, @jobType, @payload, @exceptionType, @exceptionMessage, @attempts, now());";

    private const string _insertFailedClientClockSql =
        "INSERT INTO kern_failed_jobs (queue, job_type, payload, exception_type, exception_message, attempts, failed_at) " +
        "VALUES (@queue, @jobType, @payload, @exceptionType, @exceptionMessage, @attempts, @now);";

    private const string _getSizesDbClockSql =
        "SELECT " +
        "COUNT(*) FILTER (WHERE reserved_until IS NULL AND available_at <= now()), " +
        "COUNT(*) FILTER (WHERE reserved_until IS NULL AND available_at > now()), " +
        "COUNT(*) FILTER (WHERE reserved_until IS NOT NULL), " +
        "(SELECT COUNT(*) FROM kern_failed_jobs WHERE queue = @queue) " +
        "FROM kern_jobs WHERE queue = @queue;";

    private const string _getSizesClientClockSql =
        "SELECT " +
        "COUNT(*) FILTER (WHERE reserved_until IS NULL AND available_at <= @now), " +
        "COUNT(*) FILTER (WHERE reserved_until IS NULL AND available_at > @now), " +
        "COUNT(*) FILTER (WHERE reserved_until IS NOT NULL), " +
        "(SELECT COUNT(*) FROM kern_failed_jobs WHERE queue = @queue) " +
        "FROM kern_jobs WHERE queue = @queue;";

    private const string _getFailedSql =
        "SELECT id, queue, job_type, payload::text, exception_type, exception_message, attempts, failed_at " +
        "FROM kern_failed_jobs ORDER BY failed_at DESC, id DESC LIMIT @limit;";

    private const string _retryFailedSingleDbClockSql =
        "WITH moved AS (DELETE FROM kern_failed_jobs WHERE id = @id RETURNING queue, job_type, payload, attempts) " +
        "INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at) " +
        "SELECT queue, job_type, payload, 0, GREATEST(attempts, 3), now(), now() FROM moved;";

    private const string _retryFailedSingleClientClockSql =
        "WITH moved AS (DELETE FROM kern_failed_jobs WHERE id = @id RETURNING queue, job_type, payload, attempts) " +
        "INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at) " +
        "SELECT queue, job_type, payload, 0, GREATEST(attempts, 3), @now, @now FROM moved;";

    private const string _retryFailedAllDbClockSql =
        "WITH moved AS (DELETE FROM kern_failed_jobs RETURNING queue, job_type, payload, attempts) " +
        "INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at) " +
        "SELECT queue, job_type, payload, 0, GREATEST(attempts, 3), now(), now() FROM moved;";

    private const string _retryFailedAllClientClockSql =
        "WITH moved AS (DELETE FROM kern_failed_jobs RETURNING queue, job_type, payload, attempts) " +
        "INSERT INTO kern_jobs (queue, job_type, payload, attempts, max_attempts, available_at, created_at) " +
        "SELECT queue, job_type, payload, 0, GREATEST(attempts, 3), @now, @now FROM moved;";

    private const string _clearQueueSql = "DELETE FROM kern_jobs WHERE queue = @queue;";

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private int _schemaEnsured;

    public PostgresQueueDriver(
        string connectionString,
        TimeProvider timeProvider,
        bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        KernPostgresValidator.Validate(new KernPostgresOptions
        {
            ConnectionString = connectionString
        });

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _schemaEnsured) != 0)
        {
            return;
        }

        await PostgresQueueSchema.EnsureAsync(_dataSource, cancellationToken);
        Volatile.Write(ref _schemaEnsured, 1);
    }

    public Task<QueueEnqueueResult> PushAsync(QueueEnqueueItem item, CancellationToken cancellationToken) =>
        PushAsync(item, transaction: null, cancellationToken);

    public async Task<QueueEnqueueResult> PushAsync(
        QueueEnqueueItem item,
        DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateEnqueueItem(item);

        if (transaction is not null)
        {
            NpgsqlTransaction npgsqlTransaction = transaction as NpgsqlTransaction
                ?? throw new ArgumentException(
                    $"PostgresQueueDriver requires an {nameof(NpgsqlTransaction)} when a transaction is provided.",
                    nameof(transaction));

            if (npgsqlTransaction.Connection is null)
            {
                throw new InvalidOperationException("The provided NpgsqlTransaction is no longer bound to an open connection.");
            }

            // Ensure schema on an independent connection so caller transactions are never aborted by DDL.
            await EnsureSchemaAsync(cancellationToken);
            return await ExecutePushAsync(npgsqlTransaction.Connection, npgsqlTransaction, item, cancellationToken);
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        return await ExecutePushAsync(connection, transaction: null, item, cancellationToken);
    }

    private async Task<QueueEnqueueResult> ExecutePushAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        QueueEnqueueItem item,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(
            _useClientClock ? _pushClientClockSql : _pushDbClockSql,
            connection,
            transaction);
        command.Parameters.Add("queue", NpgsqlDbType.Text).Value = item.Queue;
        command.Parameters.Add("jobType", NpgsqlDbType.Text).Value = item.JobType;
        command.Parameters.Add("payload", NpgsqlDbType.Jsonb).Value = item.PayloadJson;
        command.Parameters.Add("maxAttempts", NpgsqlDbType.Integer).Value = item.MaxAttempts;
        command.Parameters.Add("delaySeconds", NpgsqlDbType.Double).Value = ToNonNegativeSeconds(item.Delay);
        command.Parameters.Add("dedupKey", NpgsqlDbType.Text).Value = (object?)item.DeduplicationKey ?? DBNull.Value;
        AddClockParameter(command);

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is long jobId
            ? new QueueEnqueueResult(true, jobId)
            : new QueueEnqueueResult(false, null);
    }

    public async Task<int> PushBulkAsync(IReadOnlyList<QueueEnqueueItem> items, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(items);

        if (items.Count == 0)
        {
            return 0;
        }

        string[] queues = new string[items.Count];
        string[] jobTypes = new string[items.Count];
        string[] payloads = new string[items.Count];
        int[] maxAttempts = new int[items.Count];
        double[] delaysSeconds = new double[items.Count];
        string?[] dedupKeys = new string?[items.Count];

        for (int i = 0; i < items.Count; i++)
        {
            QueueEnqueueItem item = items[i];
            ValidateEnqueueItem(item);

            queues[i] = item.Queue;
            jobTypes[i] = item.JobType;
            payloads[i] = item.PayloadJson;
            maxAttempts[i] = item.MaxAttempts;
            delaysSeconds[i] = ToNonNegativeSeconds(item.Delay);
            dedupKeys[i] = item.DeduplicationKey;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_useClientClock ? _pushBulkClientClockSql : _pushBulkDbClockSql, connection);
        command.Parameters.Add("queues", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = queues;
        command.Parameters.Add("jobTypes", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = jobTypes;
        command.Parameters.Add("payloads", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = payloads;
        command.Parameters.Add("maxAttempts", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value = maxAttempts;
        command.Parameters.Add("delaysSeconds", NpgsqlDbType.Array | NpgsqlDbType.Double).Value = delaysSeconds;
        command.Parameters.Add("dedupKeys", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = dedupKeys;
        AddClockParameter(command);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ReservedJob>> ReserveBatchAsync(
        string queue,
        int batchSize,
        TimeSpan lease,
        string workerId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);

        if (batchSize <= 0)
        {
            return [];
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _reserveBatchClientClockSql : _reserveBatchDbClockSql,
            connection);
        command.Parameters.Add("queue", NpgsqlDbType.Text).Value = queue;
        command.Parameters.Add("batchSize", NpgsqlDbType.Integer).Value = batchSize;
        command.Parameters.Add("leaseSeconds", NpgsqlDbType.Double).Value = lease.TotalSeconds;
        command.Parameters.Add("workerId", NpgsqlDbType.Text).Value = workerId;
        AddClockParameter(command);

        List<ReservedJob> jobs = [];
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                jobs.Add(new ReservedJob(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetGuid(6),
                    await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken)));
            }
        }

        // UPDATE ... RETURNING does not preserve the CTE's ORDER BY order.
        jobs.Sort(static (left, right) => left.Id.CompareTo(right.Id));
        return jobs;
    }

    public async Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _reapExpiredClientClockSql : _reapExpiredDbClockSql,
            connection);
        AddClockParameter(command);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> RenewLeaseAsync(
        long jobId,
        Guid leaseToken,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _renewLeaseClientClockSql : _renewLeaseDbClockSql,
            connection);
        command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = jobId;
        command.Parameters.Add("leaseToken", NpgsqlDbType.Uuid).Value = leaseToken;
        command.Parameters.Add("leaseSeconds", NpgsqlDbType.Double).Value = lease.TotalSeconds;
        AddClockParameter(command);

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected == 1;
    }

    public async Task<bool> AckAsync(long jobId, Guid leaseToken, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_ackSql, connection);
        command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = jobId;
        command.Parameters.Add("leaseToken", NpgsqlDbType.Uuid).Value = leaseToken;

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected == 1;
    }

    public async Task<bool> ReleaseAsync(
        long jobId,
        Guid leaseToken,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _releaseClientClockSql : _releaseDbClockSql,
            connection);
        command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = jobId;
        command.Parameters.Add("leaseToken", NpgsqlDbType.Uuid).Value = leaseToken;
        command.Parameters.Add("delaySeconds", NpgsqlDbType.Double).Value = ToNonNegativeSeconds(delay);
        AddClockParameter(command);

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected == 1;
    }

    public async Task<bool> FailAsync(
        long jobId,
        Guid leaseToken,
        string exceptionType,
        string exceptionMessage,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(exceptionType);
        ArgumentNullException.ThrowIfNull(exceptionMessage);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        string queue;
        string jobType;
        string payloadJson;
        int attempts;

        await using (NpgsqlCommand deleteCommand = new(_deleteForFailSql, connection, transaction))
        {
            deleteCommand.Parameters.Add("id", NpgsqlDbType.Bigint).Value = jobId;
            deleteCommand.Parameters.Add("leaseToken", NpgsqlDbType.Uuid).Value = leaseToken;

            await using NpgsqlDataReader reader = await deleteCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.CloseAsync();
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            queue = reader.GetString(0);
            jobType = reader.GetString(1);
            payloadJson = reader.GetString(2);
            attempts = reader.GetInt32(3);
        }

        await using (NpgsqlCommand insertCommand = new(
            _useClientClock ? _insertFailedClientClockSql : _insertFailedDbClockSql,
            connection,
            transaction))
        {
            insertCommand.Parameters.Add("queue", NpgsqlDbType.Text).Value = queue;
            insertCommand.Parameters.Add("jobType", NpgsqlDbType.Text).Value = jobType;
            insertCommand.Parameters.Add("payload", NpgsqlDbType.Jsonb).Value = payloadJson;
            insertCommand.Parameters.Add("exceptionType", NpgsqlDbType.Text).Value = exceptionType;
            insertCommand.Parameters.Add("exceptionMessage", NpgsqlDbType.Text).Value = exceptionMessage;
            insertCommand.Parameters.Add("attempts", NpgsqlDbType.Integer).Value = attempts;
            AddClockParameter(insertCommand);

            await insertCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _getSizesClientClockSql : _getSizesDbClockSql,
            connection);
        command.Parameters.Add("queue", NpgsqlDbType.Text).Value = queue;
        AddClockParameter(command);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new QueueSizes(
            queue,
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3));
    }

    public async Task<IReadOnlyList<FailedJobRecord>> GetFailedAsync(int limit, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (limit <= 0)
        {
            return [];
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_getFailedSql, connection);
        command.Parameters.Add("limit", NpgsqlDbType.Integer).Value = limit;

        List<FailedJobRecord> failed = [];
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                failed.Add(new FailedJobRecord(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt32(6),
                    await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken)));
            }
        }

        return failed;
    }

    public async Task<int> RetryFailedAsync(long? failedJobId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        string sql = failedJobId.HasValue
            ? (_useClientClock ? _retryFailedSingleClientClockSql : _retryFailedSingleDbClockSql)
            : (_useClientClock ? _retryFailedAllClientClockSql : _retryFailedAllDbClockSql);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection, transaction);

        if (failedJobId is long id)
        {
            command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = id;
        }

        AddClockParameter(command);

        int retried = await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return retried;
    }

    public async Task<long> ClearAsync(string queue, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_clearQueueSql, connection);
        command.Parameters.Add("queue", NpgsqlDbType.Text).Value = queue;

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _dataSource.DisposeAsync();
    }

    private static void ValidateEnqueueItem(QueueEnqueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Queue);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.JobType);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.PayloadJson);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(item.MaxAttempts, 0);
    }

    private static double ToNonNegativeSeconds(TimeSpan duration) =>
        duration <= TimeSpan.Zero ? 0d : duration.TotalSeconds;

    private void AddClockParameter(NpgsqlCommand command)
    {
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }
    }
}
