using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Jobs.Batches;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals in PostgresJobBatchSql; user values are strictly parameterized.
public sealed class PostgresJobBatchStore : IJobBatchStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private int _schemaEnsured;

    public PostgresJobBatchStore(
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

        await PostgresJobBatchSchema.EnsureAsync(_dataSource, cancellationToken);
        Volatile.Write(ref _schemaEnsured, 1);
    }

    public async Task<JobBatchRecord> CreateBatchAsync(CreateBatchRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        InMemoryJobBatchStore.ValidateCreateRequest(request);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        DateTimeOffset createdAt;
        await using (NpgsqlCommand batchCmd = new(
            _useClientClock ? PostgresJobBatchSql.InsertBatchClientClock : PostgresJobBatchSql.InsertBatchDbClock,
            connection,
            transaction))
        {
            batchCmd.Parameters.Add("id", NpgsqlDbType.Uuid).Value = request.Id;
            batchCmd.Parameters.Add("name", NpgsqlDbType.Text).Value = request.Name;
            batchCmd.Parameters.Add("mode", NpgsqlDbType.Text).Value = request.Mode.ToDbString();
            batchCmd.Parameters.Add("allowFailures", NpgsqlDbType.Boolean).Value = request.AllowFailures;
            batchCmd.Parameters.Add("totalJobs", NpgsqlDbType.Integer).Value = request.Items.Count;
            batchCmd.Parameters.Add("thenCb", NpgsqlDbType.Jsonb).Value = (object?)PostgresJobBatchReader.SerializeCallback(request.ThenCallback) ?? DBNull.Value;
            batchCmd.Parameters.Add("catchCb", NpgsqlDbType.Jsonb).Value = (object?)PostgresJobBatchReader.SerializeCallback(request.CatchCallback) ?? DBNull.Value;
            batchCmd.Parameters.Add("finallyCb", NpgsqlDbType.Jsonb).Value = (object?)PostgresJobBatchReader.SerializeCallback(request.FinallyCallback) ?? DBNull.Value;
            AddClockParameter(batchCmd);

            await using NpgsqlDataReader reader = await batchCmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken);
        }

        int count = request.Items.Count;
        int[] sequences = new int[count];
        string[] queues = new string[count];
        string[] jobTypes = new string[count];
        string[] payloads = new string[count];
        int[] maxAttempts = new int[count];

        for (int i = 0; i < count; i++)
        {
            JobBatchItemSpec item = request.Items[i];
            sequences[i] = i;
            queues[i] = item.Queue;
            jobTypes[i] = item.JobType;
            payloads[i] = item.PayloadJson;
            maxAttempts[i] = item.MaxAttempts;
        }

        await using (NpgsqlCommand itemsCmd = new(PostgresJobBatchSql.InsertItemsBulk, connection, transaction))
        {
            itemsCmd.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = request.Id;
            itemsCmd.Parameters.Add("sequences", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value = sequences;
            itemsCmd.Parameters.Add("queues", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = queues;
            itemsCmd.Parameters.Add("jobTypes", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = jobTypes;
            itemsCmd.Parameters.Add("payloads", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = payloads;
            itemsCmd.Parameters.Add("maxAttempts", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value = maxAttempts;
            await itemsCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return new JobBatchRecord(
            request.Id, request.Name, request.Mode, JobBatchStatus.Pending, request.AllowFailures,
            count, count, 0, 0,
            request.ThenCallback, request.CatchCallback, request.FinallyCallback,
            false, false, false, createdAt, createdAt, null, null);
    }

    public async Task<JobBatchRecord?> GetBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(PostgresJobBatchSql.SelectBatch, connection);
        command.Parameters.Add("id", NpgsqlDbType.Uuid).Value = batchId;

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? await PostgresJobBatchReader.ReadBatchAsync(reader, cancellationToken)
            : null;
    }

    public async Task<JobBatchItemRecord?> GetItemAsync(Guid batchId, int sequence, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(PostgresJobBatchSql.SelectItem, connection);
        command.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = batchId;
        command.Parameters.Add("sequence", NpgsqlDbType.Integer).Value = sequence;

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? await PostgresJobBatchReader.ReadItemAsync(reader, cancellationToken)
            : null;
    }

    public async Task<IReadOnlyList<JobBatchItemRecord>> GetItemsAsync(Guid batchId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(PostgresJobBatchSql.SelectItems, connection);
        command.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = batchId;

        List<JobBatchItemRecord> items = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(await PostgresJobBatchReader.ReadItemAsync(reader, cancellationToken));
        }

        return items;
    }

    public async Task<IReadOnlyList<JobBatchSummary>> ListBatchesAsync(
        int limit,
        JobBatchStatus? statusFilter,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, KernJobsValidator.MaxBatchItems);
        if (statusFilter.HasValue && !Enum.IsDefined(statusFilter.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(statusFilter), $"Unsupported batch status '{statusFilter.Value}'.");
        }

        string sql = statusFilter.HasValue
            ? PostgresJobBatchSql.ListBatchesByStatus
            : PostgresJobBatchSql.ListBatchesAll;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.Add("limit", NpgsqlDbType.Integer).Value = limit;
        if (statusFilter is { } filter)
        {
            command.Parameters.Add("status", NpgsqlDbType.Text).Value = filter.ToDbString();
        }

        List<JobBatchSummary> summaries = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            DateTimeOffset? finishedAt = await reader.IsDBNullAsync(10, cancellationToken)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(10, cancellationToken);
            summaries.Add(new JobBatchSummary(
                reader.GetGuid(0),
                reader.GetString(1),
                JobBatchMappings.ParseMode(reader.GetString(2)),
                JobBatchMappings.ParseStatus(reader.GetString(3)),
                reader.GetBoolean(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetInt32(8),
                await reader.GetFieldValueAsync<DateTimeOffset>(9, cancellationToken),
                finishedAt));
        }

        return summaries;
    }

    public async Task<bool> MarkItemDispatchedAsync(
        Guid batchId,
        int sequence,
        long queueJobId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        JobBatchRecord? batch = await PostgresJobBatchReader.SelectBatchForUpdateAsync(connection, transaction, batchId, cancellationToken);
        if (batch is null || batch.Status == JobBatchStatus.Cancelled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        int affected;
        await using (NpgsqlCommand itemCmd = new(PostgresJobBatchSql.MarkItemDispatched, connection, transaction))
        {
            itemCmd.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = batchId;
            itemCmd.Parameters.Add("sequence", NpgsqlDbType.Integer).Value = sequence;
            itemCmd.Parameters.Add("queueJobId", NpgsqlDbType.Bigint).Value = queueJobId;
            affected = await itemCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (affected != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        if (batch.Status == JobBatchStatus.Pending)
        {
            await using NpgsqlCommand runCmd = new(
                _useClientClock ? PostgresJobBatchSql.MarkBatchRunningClientClock : PostgresJobBatchSql.MarkBatchRunningDbClock,
                connection,
                transaction);
            runCmd.Parameters.Add("id", NpgsqlDbType.Uuid).Value = batchId;
            AddClockParameter(runCmd);
            await runCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<BatchTransitionResult> CompleteItemAsync(
        Guid batchId,
        int sequence,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        JobBatchRecord? batch = await PostgresJobBatchReader.SelectBatchForUpdateAsync(connection, transaction, batchId, cancellationToken);
        if (batch is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new BatchTransitionResult(false, JobBatchStatus.Cancelled, null, null, null, null, false);
        }

        JobBatchItemRecord? item = await PostgresJobBatchReader.SelectItemForUpdateAsync(connection, transaction, batchId, sequence, cancellationToken);
        if (item is null || item.Status is not (JobBatchItemStatus.Pending or JobBatchItemStatus.Dispatched))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new BatchTransitionResult(false, batch.Status, null, null, null, null, false);
        }

        await using (NpgsqlCommand completeCmd = new(
            _useClientClock ? PostgresJobBatchSql.CompleteItemClientClock : PostgresJobBatchSql.CompleteItemDbClock,
            connection,
            transaction))
        {
            completeCmd.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = batchId;
            completeCmd.Parameters.Add("sequence", NpgsqlDbType.Integer).Value = sequence;
            AddClockParameter(completeCmd);
            await completeCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        int pendingJobs = Math.Max(0, batch.PendingJobs - 1);
        int completedJobs = batch.CompletedJobs + 1;
        int failedJobs = batch.FailedJobs;

        if (batch.Status == JobBatchStatus.Cancelled)
        {
            await UpdateBatchProgressAsync(connection, transaction, batchId, batch.Status, pendingJobs, completedJobs, failedJobs, false, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new BatchTransitionResult(true, batch.Status, null, null, null, null, false);
        }

        JobBatchItemRecord? nextChainItem = null;
        if (batch.Mode == JobBatchMode.Chain && (batch.AllowFailures || batch.Status != JobBatchStatus.Failed))
        {
            nextChainItem = await PostgresJobBatchReader.SelectNextPendingItemAsync(connection, transaction, batchId, sequence, cancellationToken);
        }

        JobBatchStatus nextStatus = batch.Status;
        bool finished = pendingJobs == 0;
        JobBatchCallbackSpec? thenCb = null;
        JobBatchCallbackSpec? finallyCb = null;

        if (finished)
        {
            bool succeeded = failedJobs == 0;
            nextStatus = succeeded ? JobBatchStatus.Completed : JobBatchStatus.Failed;
            thenCb = succeeded && !batch.ThenDispatched ? batch.ThenCallback : null;
            finallyCb = !batch.FinallyDispatched ? batch.FinallyCallback : null;
        }

        await UpdateBatchProgressAsync(connection, transaction, batchId, nextStatus, pendingJobs, completedJobs, failedJobs, finished, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new BatchTransitionResult(true, nextStatus, nextChainItem, thenCb, null, finallyCb, finished);
    }

    public async Task<BatchTransitionResult> FailItemAsync(
        Guid batchId,
        int sequence,
        string exceptionType,
        string exceptionMessage,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(exceptionType);
        ArgumentNullException.ThrowIfNull(exceptionMessage);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        JobBatchRecord? batch = await PostgresJobBatchReader.SelectBatchForUpdateAsync(connection, transaction, batchId, cancellationToken);
        if (batch is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new BatchTransitionResult(false, JobBatchStatus.Cancelled, null, null, null, null, false);
        }

        JobBatchItemRecord? item = await PostgresJobBatchReader.SelectItemForUpdateAsync(connection, transaction, batchId, sequence, cancellationToken);
        if (item is null || item.Status is not (JobBatchItemStatus.Pending or JobBatchItemStatus.Dispatched))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new BatchTransitionResult(false, batch.Status, null, null, null, null, false);
        }

        await using (NpgsqlCommand failCmd = new(
            _useClientClock ? PostgresJobBatchSql.FailItemClientClock : PostgresJobBatchSql.FailItemDbClock,
            connection,
            transaction))
        {
            failCmd.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = batchId;
            failCmd.Parameters.Add("sequence", NpgsqlDbType.Integer).Value = sequence;
            failCmd.Parameters.Add("failureType", NpgsqlDbType.Text).Value = exceptionType;
            failCmd.Parameters.Add("failureMessage", NpgsqlDbType.Text).Value = KernJobRedactor.RedactMessage(exceptionMessage);
            AddClockParameter(failCmd);
            await failCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        int pendingJobs = Math.Max(0, batch.PendingJobs - 1);
        int completedJobs = batch.CompletedJobs;
        int failedJobs = batch.FailedJobs + 1;

        if (batch.Status == JobBatchStatus.Cancelled)
        {
            await UpdateBatchProgressAsync(connection, transaction, batchId, batch.Status, pendingJobs, completedJobs, failedJobs, false, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new BatchTransitionResult(true, batch.Status, null, null, null, null, false);
        }

        JobBatchStatus nextStatus = batch.Status;
        JobBatchCallbackSpec? catchCb = !batch.CatchDispatched ? batch.CatchCallback : null;
        JobBatchItemRecord? nextChainItem = null;

        if (!batch.AllowFailures)
        {
            nextStatus = JobBatchStatus.Failed;
            int skipped = await PostgresJobBatchReader.SkipPendingItemsAsync(connection, transaction, batchId, cancellationToken);
            pendingJobs = Math.Max(0, pendingJobs - skipped);
        }
        else if (batch.Mode == JobBatchMode.Chain)
        {
            nextChainItem = await PostgresJobBatchReader.SelectNextPendingItemAsync(connection, transaction, batchId, sequence, cancellationToken);
        }

        bool finished = pendingJobs == 0;
        JobBatchCallbackSpec? finallyCb = null;
        if (finished)
        {
            nextStatus = JobBatchStatus.Failed;
            finallyCb = !batch.FinallyDispatched ? batch.FinallyCallback : null;
        }

        await UpdateBatchProgressAsync(connection, transaction, batchId, nextStatus, pendingJobs, completedJobs, failedJobs, finished, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new BatchTransitionResult(true, nextStatus, nextChainItem, null, catchCb, finallyCb, finished);
    }

    public async Task<bool> CancelBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        JobBatchRecord? batch = await PostgresJobBatchReader.SelectBatchForUpdateAsync(connection, transaction, batchId, cancellationToken);
        if (batch is null || batch.Status is JobBatchStatus.Completed or JobBatchStatus.Failed or JobBatchStatus.Cancelled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        int skipped = await PostgresJobBatchReader.SkipPendingItemsAsync(connection, transaction, batchId, cancellationToken);
        int pendingJobs = Math.Max(0, batch.PendingJobs - skipped);

        await using NpgsqlCommand cancelCmd = new(
            _useClientClock ? PostgresJobBatchSql.CancelBatchClientClock : PostgresJobBatchSql.CancelBatchDbClock,
            connection,
            transaction);
        cancelCmd.Parameters.Add("id", NpgsqlDbType.Uuid).Value = batchId;
        cancelCmd.Parameters.Add("pendingJobs", NpgsqlDbType.Integer).Value = pendingJobs;
        AddClockParameter(cancelCmd);
        await cancelCmd.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> MarkCallbackDispatchedAsync(
        Guid batchId,
        string callbackKind,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        string sql = callbackKind switch
        {
            "then" => _useClientClock ? PostgresJobBatchSql.MarkThenDispatchedClientClock : PostgresJobBatchSql.MarkThenDispatchedDbClock,
            "catch" => _useClientClock ? PostgresJobBatchSql.MarkCatchDispatchedClientClock : PostgresJobBatchSql.MarkCatchDispatchedDbClock,
            "finally" => _useClientClock ? PostgresJobBatchSql.MarkFinallyDispatchedClientClock : PostgresJobBatchSql.MarkFinallyDispatchedDbClock,
            _ => throw new ArgumentException($"Unknown callback kind '{callbackKind}'.", nameof(callbackKind)),
        };

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.Add("id", NpgsqlDbType.Uuid).Value = batchId;
        AddClockParameter(command);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _dataSource.DisposeAsync();
    }

    private async Task UpdateBatchProgressAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid batchId,
        JobBatchStatus status,
        int pendingJobs,
        int completedJobs,
        int failedJobs,
        bool finished,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(
            _useClientClock ? PostgresJobBatchSql.UpdateBatchProgressClientClock : PostgresJobBatchSql.UpdateBatchProgressDbClock,
            connection,
            transaction);
        command.Parameters.Add("id", NpgsqlDbType.Uuid).Value = batchId;
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = status.ToDbString();
        command.Parameters.Add("pendingJobs", NpgsqlDbType.Integer).Value = pendingJobs;
        command.Parameters.Add("completedJobs", NpgsqlDbType.Integer).Value = completedJobs;
        command.Parameters.Add("failedJobs", NpgsqlDbType.Integer).Value = failedJobs;
        command.Parameters.Add("finished", NpgsqlDbType.Boolean).Value = finished;
        AddClockParameter(command);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private void AddClockParameter(NpgsqlCommand command)
    {
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }
    }
}
