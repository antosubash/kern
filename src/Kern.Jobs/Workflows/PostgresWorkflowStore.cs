using System.Text.Json;
using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Jobs.Workflows;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresWorkflowStore : IWorkflowStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private int _schemaEnsured;

    public PostgresWorkflowStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _schemaEnsured) != 0)
        {
            return;
        }

        await PostgresWorkflowSchema.EnsureAsync(_dataSource, cancellationToken);
        Volatile.Write(ref _schemaEnsured, 1);
    }

    public async Task<WorkflowStartResult> CreateRunAsync(WorkflowCreateRequest request, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkflowName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Queue);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.InputJson);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(request.MaxAttempts, 0);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using (NpgsqlCommand command = ClockedCommand(
            connection, null, PostgresWorkflowSql.CreateRunDbClock, PostgresWorkflowSql.CreateRunClientClock,
            ("runId", NpgsqlDbType.Uuid, request.RunId), ("workflowName", NpgsqlDbType.Text, request.WorkflowName),
            ("queue", NpgsqlDbType.Text, request.Queue), ("input", NpgsqlDbType.Jsonb, request.InputJson),
            ("maxAttempts", NpgsqlDbType.Integer, request.MaxAttempts),
            ("dedupKey", NpgsqlDbType.Text, (object?)request.DeduplicationKey ?? DBNull.Value)))
        {
            if (await command.ExecuteScalarAsync(cancellationToken) is Guid insertedId)
            {
                return new WorkflowStartResult(true, insertedId);
            }
        }

        if (request.DeduplicationKey is null)
        {
            throw new InvalidOperationException("Workflow run creation returned no identifier.");
        }

        await using NpgsqlCommand select = Command(
            connection, null, PostgresWorkflowSql.SelectDedupRunId,
            ("workflowName", NpgsqlDbType.Text, request.WorkflowName), ("dedupKey", NpgsqlDbType.Text, request.DeduplicationKey));
        return await select.ExecuteScalarAsync(cancellationToken) is Guid existingId
            ? new WorkflowStartResult(false, existingId)
            : throw new InvalidOperationException("Deduplicated workflow run could not be located.");
    }

    public async Task<LeasedWorkflowRun?> TryAcquireRunLeaseAsync(
        Guid runId, string workerId, TimeSpan lease, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        Guid leasedRunId, leaseToken;
        string workflowName, queue, inputJson;
        int version;
        DateTimeOffset leaseUntil, storeNow;

        await using (NpgsqlCommand command = ClockedCommand(
            connection, null, PostgresWorkflowSql.AcquireLeaseDbClock, PostgresWorkflowSql.AcquireLeaseClientClock,
            ("runId", NpgsqlDbType.Uuid, runId), ("workerId", NpgsqlDbType.Text, workerId),
            ("leaseSeconds", NpgsqlDbType.Double, lease.TotalSeconds)))
        {
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            leasedRunId = reader.GetGuid(0);
            workflowName = reader.GetString(1);
            queue = reader.GetString(2);
            inputJson = reader.GetString(3);
            version = reader.GetInt32(4);
            leaseToken = reader.GetGuid(5);
            leaseUntil = await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken);
            storeNow = await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken);
        }

        return new LeasedWorkflowRun(
            leasedRunId, workflowName, queue, inputJson, version, leaseToken, leaseUntil, storeNow,
            await ReadStepsAsync(connection, leasedRunId, cancellationToken),
            await ReadTokensAsync(connection, leasedRunId, cancellationToken));
    }

    public Task<bool> RenewRunLeaseAsync(Guid runId, Guid leaseToken, TimeSpan lease, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        return ExecuteClockedSingleAsync(
            PostgresWorkflowSql.RenewLeaseDbClock, PostgresWorkflowSql.RenewLeaseClientClock, cancellationToken,
            ("runId", NpgsqlDbType.Uuid, runId), ("leaseToken", NpgsqlDbType.Uuid, leaseToken),
            ("leaseSeconds", NpgsqlDbType.Double, lease.TotalSeconds));
    }

    public async Task<bool> AppendStepAsync(
        Guid runId, Guid leaseToken, int sequence, string stepKey, string stepKind, string? outputJson, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepKind);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await TouchRunVersionAsync(connection, transaction, runId, leaseToken, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await InsertStepAsync(connection, transaction, runId, sequence, stepKey, stepKind, outputJson, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<WorkflowSleepSuspendResult> SuspendForSleepAsync(
        Guid runId, Guid leaseToken, int sequence, string stepKey,
        TimeSpan? relativeDelay, DateTimeOffset? absoluteWakeAt, bool stepAlreadyRecorded, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepKey);
        if (relativeDelay.HasValue == absoluteWakeAt.HasValue)
        {
            throw new ArgumentException("Specify either relativeDelay or absoluteWakeAt, but not both.");
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        DateTimeOffset wakeAt;
        await using (NpgsqlCommand command = relativeDelay is TimeSpan delay
            ? ClockedCommand(connection, transaction, PostgresWorkflowSql.SuspendSleepRelativeDbClock, PostgresWorkflowSql.SuspendSleepRelativeClientClock,
                ("runId", NpgsqlDbType.Uuid, runId), ("leaseToken", NpgsqlDbType.Uuid, leaseToken), ("delaySeconds", NpgsqlDbType.Double, ToNonNegativeSeconds(delay)))
            : ClockedCommand(connection, transaction, PostgresWorkflowSql.SuspendSleepAbsoluteDbClock, PostgresWorkflowSql.SuspendSleepAbsoluteClientClock,
                ("runId", NpgsqlDbType.Uuid, runId), ("leaseToken", NpgsqlDbType.Uuid, leaseToken), ("wakeAt", NpgsqlDbType.TimestampTz, absoluteWakeAt.GetValueOrDefault().ToUniversalTime())))
        {
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.CloseAsync();
                await transaction.RollbackAsync(cancellationToken);
                return new WorkflowSleepSuspendResult(false, default);
            }

            wakeAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken);
        }

        if (!stepAlreadyRecorded)
        {
            await InsertStepAsync(connection, transaction, runId, sequence, stepKey, "sleep", JsonSerializer.Serialize(new { wakeAt }), cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new WorkflowSleepSuspendResult(true, wakeAt);
    }

    public async Task<WorkflowWaitSuspendResult> SuspendForWaitAsync(
        Guid runId, Guid leaseToken, int sequence, string stepKey,
        string tokenId, TimeSpan? timeout, bool stepAlreadyRecorded, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenId);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        bool missingToken = false;
        DateTimeOffset? expiresAt = null;
        if (stepAlreadyRecorded)
        {
            await using NpgsqlCommand existingCommand = Command(
                connection, transaction, PostgresWorkflowSql.SelectExistingTokenExpiresAt,
                ("tokenId", NpgsqlDbType.Text, tokenId), ("runId", NpgsqlDbType.Uuid, runId));
            await using NpgsqlDataReader reader = await existingCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                missingToken = true;
            }
            else if (!await reader.IsDBNullAsync(0, cancellationToken))
            {
                expiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken);
            }
        }
        else if (timeout is TimeSpan t)
        {
            await using NpgsqlCommand expiresCommand = ClockedCommand(
                connection, transaction, PostgresWorkflowSql.SelectExpiresAtDbClock, PostgresWorkflowSql.SelectExpiresAtClientClock,
                ("timeoutSeconds", NpgsqlDbType.Double, ToNonNegativeSeconds(t)));
            await using NpgsqlDataReader reader = await expiresCommand.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            expiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken);
        }

        object dbExpiresAt = expiresAt.HasValue ? expiresAt.Value.ToUniversalTime() : DBNull.Value;
        await using (NpgsqlCommand suspendCommand = ClockedCommand(
            connection, transaction, PostgresWorkflowSql.SuspendWaitDbClock, PostgresWorkflowSql.SuspendWaitClientClock,
            ("runId", NpgsqlDbType.Uuid, runId), ("leaseToken", NpgsqlDbType.Uuid, leaseToken), ("expiresAt", NpgsqlDbType.TimestampTz, dbExpiresAt)))
        {
            if (await suspendCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new WorkflowWaitSuspendResult(false, tokenId, null);
            }
        }

        if (missingToken)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new InvalidOperationException($"Workflow wait token '{tokenId}' missing for run {runId} step {sequence}.");
        }

        if (!stepAlreadyRecorded)
        {
            await InsertStepAsync(connection, transaction, runId, sequence, stepKey, "wait", JsonSerializer.Serialize(new { tokenId }), cancellationToken);
            int inserted = await ExecuteClockedNonQueryAsync(connection, transaction,
                PostgresWorkflowSql.InsertTokenDbClock, PostgresWorkflowSql.InsertTokenClientClock, cancellationToken,
                ("tokenId", NpgsqlDbType.Text, tokenId), ("runId", NpgsqlDbType.Uuid, runId),
                ("sequence", NpgsqlDbType.Integer, sequence), ("stepKey", NpgsqlDbType.Text, stepKey), ("expiresAt", NpgsqlDbType.TimestampTz, dbExpiresAt));
            if (inserted != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new InvalidOperationException($"Workflow wait token '{tokenId}' already exists.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new WorkflowWaitSuspendResult(true, tokenId, expiresAt);
    }

    public async Task<bool> MarkTokenExpiredAsync(Guid runId, Guid leaseToken, string tokenId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenId);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await TouchRunVersionAsync(connection, transaction, runId, leaseToken, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await ExecuteNonQueryAsync(connection, transaction, PostgresWorkflowSql.MarkTokenExpired, cancellationToken,
            ("tokenId", NpgsqlDbType.Text, tokenId), ("runId", NpgsqlDbType.Uuid, runId));
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public Task<bool> CompleteRunAsync(Guid runId, Guid leaseToken, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return ExecuteClockedSingleAsync(
            PostgresWorkflowSql.CompleteRunDbClock, PostgresWorkflowSql.CompleteRunClientClock, cancellationToken,
            ("runId", NpgsqlDbType.Uuid, runId), ("leaseToken", NpgsqlDbType.Uuid, leaseToken));
    }

    public Task<bool> FailRunPermanentlyAsync(
        Guid runId, Guid leaseToken, string failureType, string failureMessage, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(failureType);
        ArgumentNullException.ThrowIfNull(failureMessage);
        return ExecuteClockedSingleAsync(
            PostgresWorkflowSql.FailRunPermanentlyDbClock, PostgresWorkflowSql.FailRunPermanentlyClientClock, cancellationToken,
            ("runId", NpgsqlDbType.Uuid, runId), ("leaseToken", NpgsqlDbType.Uuid, leaseToken),
            ("failureType", NpgsqlDbType.Text, failureType), ("failureMessage", NpgsqlDbType.Text, failureMessage));
    }

    public async Task<WorkflowFailureOutcome> RecordFailureOrRetryAsync(
        Guid runId, Guid leaseToken, string failureType, string failureMessage, int maxAttempts, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(failureType);
        ArgumentNullException.ThrowIfNull(failureMessage);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxAttempts, 0);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = ClockedCommand(
            connection, null, PostgresWorkflowSql.RecordFailureDbClock, PostgresWorkflowSql.RecordFailureClientClock,
            ("runId", NpgsqlDbType.Uuid, runId), ("leaseToken", NpgsqlDbType.Uuid, leaseToken),
            ("failureType", NpgsqlDbType.Text, failureType), ("failureMessage", NpgsqlDbType.Text, failureMessage),
            ("maxAttempts", NpgsqlDbType.Integer, maxAttempts));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return !await reader.ReadAsync(cancellationToken)
            ? new WorkflowFailureOutcome(false, false, 0)
            : new WorkflowFailureOutcome(true, ParseStatus(reader.GetString(0)) == WorkflowStatus.Failed, reader.GetInt32(1));
    }

    public async Task<WorkflowTokenResolveResult> ResolveTokenAsync(string tokenId, string payloadJson, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenId);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid runId;
        WorkflowStatus runStatus;
        DateTimeOffset dbNow;
        await using (NpgsqlCommand lockRun = ClockedCommand(
            connection, transaction, PostgresWorkflowSql.LockRunForTokenUpdateDbClock, PostgresWorkflowSql.LockRunForTokenUpdateClientClock,
            ("tokenId", NpgsqlDbType.Text, tokenId)))
        {
            await using NpgsqlDataReader reader = await lockRun.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.CloseAsync();
                await transaction.RollbackAsync(cancellationToken);
                return new WorkflowTokenResolveResult(false, null, "Token was not found.");
            }

            runId = reader.GetGuid(0);
            runStatus = ParseStatus(reader.GetString(1));
            dbNow = await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken);
        }

        if (runStatus is WorkflowStatus.Completed or WorkflowStatus.Failed or WorkflowStatus.Cancelled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new WorkflowTokenResolveResult(false, runId, "Workflow run has already finished.");
        }

        string tokenStatus;
        DateTimeOffset? expiresAt;
        await using (NpgsqlCommand lockToken = Command(
            connection, transaction, PostgresWorkflowSql.SelectTokenRowForUpdate,
            ("tokenId", NpgsqlDbType.Text, tokenId), ("runId", NpgsqlDbType.Uuid, runId)))
        {
            await using NpgsqlDataReader reader = await lockToken.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.CloseAsync();
                await transaction.RollbackAsync(cancellationToken);
                return new WorkflowTokenResolveResult(false, null, "Token was not found.");
            }

            tokenStatus = reader.GetString(0);
            expiresAt = await ReadOptionalTimestampAsync(reader, 1, cancellationToken);
        }

        if (!string.Equals(tokenStatus, "pending", StringComparison.Ordinal))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new WorkflowTokenResolveResult(false, runId, "Token is no longer pending.");
        }

        if (expiresAt.HasValue && expiresAt.Value <= dbNow)
        {
            await ExecuteNonQueryAsync(connection, transaction, PostgresWorkflowSql.MarkTokenExpired, cancellationToken,
                ("tokenId", NpgsqlDbType.Text, tokenId), ("runId", NpgsqlDbType.Uuid, runId));
            await transaction.CommitAsync(cancellationToken);
            return new WorkflowTokenResolveResult(false, runId, "Token has expired.");
        }

        await ExecuteClockedNonQueryAsync(connection, transaction,
            PostgresWorkflowSql.ResolveTokenRowDbClock, PostgresWorkflowSql.ResolveTokenRowClientClock, cancellationToken,
            ("tokenId", NpgsqlDbType.Text, tokenId), ("payload", NpgsqlDbType.Jsonb, payloadJson));
        await ExecuteClockedNonQueryAsync(connection, transaction,
            PostgresWorkflowSql.WakeRunFromWaitDbClock, PostgresWorkflowSql.WakeRunFromWaitClientClock, cancellationToken,
            ("runId", NpgsqlDbType.Uuid, runId));
        await transaction.CommitAsync(cancellationToken);
        return new WorkflowTokenResolveResult(true, runId, null);
    }

    public async Task<bool> CancelRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await ExecuteClockedNonQueryAsync(connection, transaction,
                PostgresWorkflowSql.CancelRunDbClock, PostgresWorkflowSql.CancelRunClientClock, cancellationToken,
                ("runId", NpgsqlDbType.Uuid, runId)) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await ExecuteNonQueryAsync(connection, transaction, PostgresWorkflowSql.CancelPendingTokens, cancellationToken,
            ("runId", NpgsqlDbType.Uuid, runId));
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<WorkflowRunDetails?> GetDetailsAsync(Guid runId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        WorkflowRunSummary summary;
        await using (NpgsqlCommand command = Command(connection, null, PostgresWorkflowSql.SelectRunSummary, ("runId", NpgsqlDbType.Uuid, runId)))
        {
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            summary = await ReadSummaryAsync(reader, cancellationToken);
        }

        return new WorkflowRunDetails(summary,
            await ReadStepsAsync(connection, runId, cancellationToken),
            await ReadTokensAsync(connection, runId, cancellationToken));
    }

    public async Task<IReadOnlyList<WorkflowRunSummary>> ListRunsAsync(WorkflowStatus? status, int limit, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (limit <= 0)
        {
            return [];
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = status is WorkflowStatus filter
            ? Command(connection, null, PostgresWorkflowSql.ListRunsByStatus, ("status", NpgsqlDbType.Text, ToDbStatus(filter)), ("limit", NpgsqlDbType.Integer, limit))
            : Command(connection, null, PostgresWorkflowSql.ListRunsAll, ("limit", NpgsqlDbType.Integer, limit));

        List<WorkflowRunSummary> runs = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(await ReadSummaryAsync(reader, cancellationToken));
        }

        return runs;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _dataSource.DisposeAsync();
        }
    }

    private async Task<bool> ExecuteClockedSingleAsync(
        string dbClockSql, string clientClockSql, CancellationToken cancellationToken,
        params (string Name, NpgsqlDbType Type, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        return await ExecuteClockedNonQueryAsync(connection, null, dbClockSql, clientClockSql, cancellationToken, parameters) == 1;
    }

    private async Task<bool> TouchRunVersionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, Guid leaseToken, CancellationToken cancellationToken) =>
        await ExecuteClockedNonQueryAsync(connection, transaction,
            PostgresWorkflowSql.TouchRunVersionDbClock, PostgresWorkflowSql.TouchRunVersionClientClock, cancellationToken,
            ("runId", NpgsqlDbType.Uuid, runId), ("leaseToken", NpgsqlDbType.Uuid, leaseToken)) == 1;

    private async Task InsertStepAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, int sequence, string stepKey, string stepKind, string? outputJson, CancellationToken cancellationToken) =>
        await ExecuteClockedNonQueryAsync(connection, transaction,
            PostgresWorkflowSql.InsertStepDbClock, PostgresWorkflowSql.InsertStepClientClock, cancellationToken,
            ("runId", NpgsqlDbType.Uuid, runId), ("sequence", NpgsqlDbType.Integer, sequence),
            ("stepKey", NpgsqlDbType.Text, stepKey), ("stepKind", NpgsqlDbType.Text, stepKind),
            ("output", NpgsqlDbType.Jsonb, (object?)outputJson ?? DBNull.Value));

    private async Task<int> ExecuteClockedNonQueryAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string dbClockSql, string clientClockSql,
        CancellationToken cancellationToken, params (string Name, NpgsqlDbType Type, object Value)[] parameters)
    {
        await using NpgsqlCommand command = ClockedCommand(connection, transaction, dbClockSql, clientClockSql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> ExecuteNonQueryAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql,
        CancellationToken cancellationToken, params (string Name, NpgsqlDbType Type, object Value)[] parameters)
    {
        await using NpgsqlCommand command = Command(connection, transaction, sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<WorkflowStepRecord>> ReadStepsAsync(NpgsqlConnection connection, Guid runId, CancellationToken cancellationToken)
    {
        List<WorkflowStepRecord> steps = [];
        await using NpgsqlCommand command = Command(connection, null, PostgresWorkflowSql.SelectStepsByRunId, ("runId", NpgsqlDbType.Uuid, runId));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            steps.Add(new WorkflowStepRecord(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
                await ReadOptionalStringAsync(reader, 4, cancellationToken), await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken)));
        }

        return steps;
    }

    private static async Task<IReadOnlyList<WorkflowTokenRecord>> ReadTokensAsync(NpgsqlConnection connection, Guid runId, CancellationToken cancellationToken)
    {
        List<WorkflowTokenRecord> tokens = [];
        await using NpgsqlCommand command = Command(connection, null, PostgresWorkflowSql.SelectTokensByRunId, ("runId", NpgsqlDbType.Uuid, runId));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tokens.Add(new WorkflowTokenRecord(reader.GetString(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4),
                await ReadOptionalStringAsync(reader, 5, cancellationToken), await ReadOptionalTimestampAsync(reader, 6, cancellationToken),
                await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken), await ReadOptionalTimestampAsync(reader, 8, cancellationToken)));
        }

        return tokens;
    }

    private static async Task<WorkflowRunSummary> ReadSummaryAsync(NpgsqlDataReader reader, CancellationToken cancellationToken) =>
        new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), ParseStatus(reader.GetString(3)), reader.GetInt32(4),
            await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken), await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken),
            await ReadOptionalTimestampAsync(reader, 7, cancellationToken), await ReadOptionalTimestampAsync(reader, 8, cancellationToken),
            await ReadOptionalStringAsync(reader, 9, cancellationToken), await ReadOptionalStringAsync(reader, 10, cancellationToken));

    private static async Task<string?> ReadOptionalStringAsync(NpgsqlDataReader reader, int ordinal, CancellationToken cancellationToken) =>
        await reader.IsDBNullAsync(ordinal, cancellationToken) ? null : reader.GetString(ordinal);

    private static async Task<DateTimeOffset?> ReadOptionalTimestampAsync(NpgsqlDataReader reader, int ordinal, CancellationToken cancellationToken) =>
        await reader.IsDBNullAsync(ordinal, cancellationToken) ? null : await reader.GetFieldValueAsync<DateTimeOffset>(ordinal, cancellationToken);

    private NpgsqlCommand ClockedCommand(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string dbClockSql, string clientClockSql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = Command(connection, transaction, _useClientClock ? clientClockSql : dbClockSql, parameters);
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        return command;
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = transaction is null ? new NpgsqlCommand(sql, connection) : new NpgsqlCommand(sql, connection, transaction);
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

    private static double ToNonNegativeSeconds(TimeSpan duration) => duration <= TimeSpan.Zero ? 0d : duration.TotalSeconds;

    private static string ToDbStatus(WorkflowStatus status) => PostgresWorkflowSql.ToDbStatus(status);

    private static WorkflowStatus ParseStatus(string status) => PostgresWorkflowSql.ParseStatus(status);
}
