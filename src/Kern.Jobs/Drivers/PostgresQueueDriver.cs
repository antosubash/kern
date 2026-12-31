using System.Data.Common;
using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Jobs.Drivers;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals in PostgresQueueSql; user values are strictly parameterized.
public sealed class PostgresQueueDriver : IQueueDriver, IAsyncDisposable
{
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

    public async Task<int> PushBulkAsync(IReadOnlyList<QueueEnqueueItem> items, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(items);

        if (items.Count == 0)
        {
            return 0;
        }

        bool hasReplaceExisting = false;
        for (int i = 0; i < items.Count; i++)
        {
            ValidateEnqueueItem(items[i]);
            if (items[i].ReplaceExisting && items[i].DeduplicationKey is not null)
            {
                hasReplaceExisting = true;
            }
        }

        if (hasReplaceExisting)
        {
            await using NpgsqlConnection txConnection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using NpgsqlTransaction transaction = await txConnection.BeginTransactionAsync(cancellationToken);
            int affected = 0;
            for (int i = 0; i < items.Count; i++)
            {
                if ((await ExecutePushAsync(txConnection, transaction, items[i], cancellationToken)).Enqueued)
                {
                    affected++;
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return affected;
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
            queues[i] = item.Queue;
            jobTypes[i] = item.JobType;
            payloads[i] = item.PayloadJson;
            maxAttempts[i] = item.MaxAttempts;
            delaysSeconds[i] = ToNonNegativeSeconds(item.Delay);
            dedupKeys[i] = item.DeduplicationKey;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? PostgresQueueSql.PushBulkClientClock : PostgresQueueSql.PushBulkDbClock,
            connection);
        command.Parameters.Add("queues", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = queues;
        command.Parameters.Add("jobTypes", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = jobTypes;
        command.Parameters.Add("payloads", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = payloads;
        command.Parameters.Add("maxAttempts", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value = maxAttempts;
        command.Parameters.Add("delaysSeconds", NpgsqlDbType.Array | NpgsqlDbType.Double).Value = delaysSeconds;
        command.Parameters.Add("dedupKeys", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = dedupKeys;
        AddClockParameter(command);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long?> FindByDeduplicationKeyAsync(
        string queue,
        string deduplicationKey,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        KernJobsValidator.ValidateKey(deduplicationKey, nameof(deduplicationKey));

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(PostgresQueueSql.FindByDeduplicationKey, connection);
        command.Parameters.Add("queue", NpgsqlDbType.Text).Value = queue;
        command.Parameters.Add("dedupKey", NpgsqlDbType.Text).Value = deduplicationKey;

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is long jobId ? jobId : null;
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
            _useClientClock ? PostgresQueueSql.ReserveBatchClientClock : PostgresQueueSql.ReserveBatchDbClock,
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
            _useClientClock ? PostgresQueueSql.ReapExpiredClientClock : PostgresQueueSql.ReapExpiredDbClock,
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
            _useClientClock ? PostgresQueueSql.RenewLeaseClientClock : PostgresQueueSql.RenewLeaseDbClock,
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
        await using NpgsqlCommand command = new(PostgresQueueSql.Ack, connection);
        command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = jobId;
        command.Parameters.Add("leaseToken", NpgsqlDbType.Uuid).Value = leaseToken;

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected == 1;
    }

    public async Task<bool> ReleaseAsync(
        long jobId,
        Guid leaseToken,
        TimeSpan delay,
        CancellationToken cancellationToken,
        bool preserveAttempt = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? PostgresQueueSql.ReleaseClientClock : PostgresQueueSql.ReleaseDbClock,
            connection);
        command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = jobId;
        command.Parameters.Add("leaseToken", NpgsqlDbType.Uuid).Value = leaseToken;
        command.Parameters.Add("delaySeconds", NpgsqlDbType.Double).Value = ToNonNegativeSeconds(delay);
        command.Parameters.Add("preserveAttempt", NpgsqlDbType.Boolean).Value = preserveAttempt;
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

        await using (NpgsqlCommand deleteCommand = new(PostgresQueueSql.DeleteForFail, connection, transaction))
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
            _useClientClock ? PostgresQueueSql.InsertFailedClientClock : PostgresQueueSql.InsertFailedDbClock,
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
            _useClientClock ? PostgresQueueSql.GetSizesClientClock : PostgresQueueSql.GetSizesDbClock,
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
        await using NpgsqlCommand command = new(PostgresQueueSql.GetFailed, connection);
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
            ? (_useClientClock ? PostgresQueueSql.RetryFailedSingleClientClock : PostgresQueueSql.RetryFailedSingleDbClock)
            : (_useClientClock ? PostgresQueueSql.RetryFailedAllClientClock : PostgresQueueSql.RetryFailedAllDbClock);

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

    public async Task<int> ForgetFailedAsync(long? failedJobId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (failedJobId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(failedJobId), "Failed job ID must be greater than zero.");
        }

        string sql = failedJobId.HasValue ? PostgresQueueSql.ForgetFailedSingle : PostgresQueueSql.ForgetFailedAll;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        if (failedJobId is long id)
        {
            command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = id;
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> ClearAsync(string queue, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(PostgresQueueSql.ClearQueue, connection);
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

    private async Task<QueueEnqueueResult> ExecutePushAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        QueueEnqueueItem item,
        CancellationToken cancellationToken)
    {
        string sql = item.ReplaceExisting && item.DeduplicationKey is not null
            ? (_useClientClock ? PostgresQueueSql.PushReplaceClientClock : PostgresQueueSql.PushReplaceDbClock)
            : (_useClientClock ? PostgresQueueSql.PushClientClock : PostgresQueueSql.PushDbClock);
        await using NpgsqlCommand command = new(sql, connection, transaction);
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

    private static void ValidateEnqueueItem(QueueEnqueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Queue);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.JobType);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.PayloadJson);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(item.MaxAttempts, 0);

        if (item.DeduplicationKey is not null)
        {
            KernJobsValidator.ValidateKey(item.DeduplicationKey, nameof(item.DeduplicationKey));
        }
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
