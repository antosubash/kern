using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Outbox;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresOutboxStore : IOutboxStore, IAsyncDisposable
{
    private const string _insertDbClockSql =
        "INSERT INTO kern_outbox_messages (kind, payload, dedup_key, max_attempts, available_at, created_at) " +
        "VALUES (@kind, @payload, @dedupKey, @maxAttempts, now() + make_interval(secs => @delaySeconds), now()) " +
        "ON CONFLICT (dedup_key) WHERE dedup_key IS NOT NULL DO NOTHING RETURNING id;";

    private const string _insertClientClockSql =
        "INSERT INTO kern_outbox_messages (kind, payload, dedup_key, max_attempts, available_at, created_at) " +
        "VALUES (@kind, @payload, @dedupKey, @maxAttempts, @now + make_interval(secs => @delaySeconds), @now) " +
        "ON CONFLICT (dedup_key) WHERE dedup_key IS NOT NULL DO NOTHING RETURNING id;";

    private const string _claimBatchDbClockSql =
        "WITH next_messages AS (" +
        "SELECT id FROM kern_outbox_messages " +
        "WHERE dispatched_at IS NULL AND failed_at IS NULL AND available_at <= now() " +
        "AND (reserved_until IS NULL OR reserved_until <= now()) " +
        "ORDER BY available_at, id FOR UPDATE SKIP LOCKED LIMIT @batchSize) " +
        "UPDATE kern_outbox_messages AS m " +
        "SET reserved_until = now() + make_interval(secs => @leaseSeconds), " +
        "reserved_by = @workerId, lease_token = gen_random_uuid(), attempts = m.attempts + 1 " +
        "FROM next_messages WHERE m.id = next_messages.id " +
        "RETURNING m.id, m.kind, m.payload::text, m.dedup_key, m.attempts, m.max_attempts, m.lease_token, m.reserved_until, m.created_at;";

    private const string _claimBatchClientClockSql =
        "WITH next_messages AS (" +
        "SELECT id FROM kern_outbox_messages " +
        "WHERE dispatched_at IS NULL AND failed_at IS NULL AND available_at <= @now " +
        "AND (reserved_until IS NULL OR reserved_until <= @now) " +
        "ORDER BY available_at, id FOR UPDATE SKIP LOCKED LIMIT @batchSize) " +
        "UPDATE kern_outbox_messages AS m " +
        "SET reserved_until = @now + make_interval(secs => @leaseSeconds), " +
        "reserved_by = @workerId, lease_token = gen_random_uuid(), attempts = m.attempts + 1 " +
        "FROM next_messages WHERE m.id = next_messages.id " +
        "RETURNING m.id, m.kind, m.payload::text, m.dedup_key, m.attempts, m.max_attempts, m.lease_token, m.reserved_until, m.created_at;";

    private const string _ackDbClockSql =
        "UPDATE kern_outbox_messages " +
        "SET dispatched_at = now(), reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "last_error_type = NULL, last_error_message = NULL " +
        "WHERE id = @id AND lease_token = @leaseToken AND dispatched_at IS NULL AND failed_at IS NULL;";

    private const string _ackClientClockSql =
        "UPDATE kern_outbox_messages " +
        "SET dispatched_at = @now, reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "last_error_type = NULL, last_error_message = NULL " +
        "WHERE id = @id AND lease_token = @leaseToken AND dispatched_at IS NULL AND failed_at IS NULL;";

    private const string _failRetryDbClockSql =
        "UPDATE kern_outbox_messages " +
        "SET available_at = now() + make_interval(secs => @retrySeconds), " +
        "reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "last_error_type = @errorType, last_error_message = @errorMessage " +
        "WHERE id = @id AND lease_token = @leaseToken AND dispatched_at IS NULL AND failed_at IS NULL;";

    private const string _failRetryClientClockSql =
        "UPDATE kern_outbox_messages " +
        "SET available_at = @now + make_interval(secs => @retrySeconds), " +
        "reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "last_error_type = @errorType, last_error_message = @errorMessage " +
        "WHERE id = @id AND lease_token = @leaseToken AND dispatched_at IS NULL AND failed_at IS NULL;";

    private const string _failDeadLetterDbClockSql =
        "UPDATE kern_outbox_messages " +
        "SET failed_at = now(), reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "last_error_type = @errorType, last_error_message = @errorMessage " +
        "WHERE id = @id AND lease_token = @leaseToken AND dispatched_at IS NULL AND failed_at IS NULL;";

    private const string _failDeadLetterClientClockSql =
        "UPDATE kern_outbox_messages " +
        "SET failed_at = @now, reserved_until = NULL, reserved_by = NULL, lease_token = NULL, " +
        "last_error_type = @errorType, last_error_message = @errorMessage " +
        "WHERE id = @id AND lease_token = @leaseToken AND dispatched_at IS NULL AND failed_at IS NULL;";

    private const string _getStatsDbClockSql =
        "SELECT " +
        "COUNT(*) FILTER (WHERE dispatched_at IS NULL AND failed_at IS NULL AND (reserved_until IS NULL OR reserved_until <= now()) AND available_at <= now()), " +
        "COUNT(*) FILTER (WHERE dispatched_at IS NULL AND failed_at IS NULL AND (reserved_until IS NULL OR reserved_until <= now()) AND available_at > now()), " +
        "COUNT(*) FILTER (WHERE dispatched_at IS NULL AND failed_at IS NULL AND reserved_until IS NOT NULL AND reserved_until > now()), " +
        "COUNT(*) FILTER (WHERE dispatched_at IS NOT NULL), " +
        "COUNT(*) FILTER (WHERE failed_at IS NOT NULL) " +
        "FROM kern_outbox_messages;";

    private const string _getStatsClientClockSql =
        "SELECT " +
        "COUNT(*) FILTER (WHERE dispatched_at IS NULL AND failed_at IS NULL AND (reserved_until IS NULL OR reserved_until <= @now) AND available_at <= @now), " +
        "COUNT(*) FILTER (WHERE dispatched_at IS NULL AND failed_at IS NULL AND (reserved_until IS NULL OR reserved_until <= @now) AND available_at > @now), " +
        "COUNT(*) FILTER (WHERE dispatched_at IS NULL AND failed_at IS NULL AND reserved_until IS NOT NULL AND reserved_until > @now), " +
        "COUNT(*) FILTER (WHERE dispatched_at IS NOT NULL), " +
        "COUNT(*) FILTER (WHERE failed_at IS NOT NULL) " +
        "FROM kern_outbox_messages;";

    private const string _pruneDbClockSql =
        "DELETE FROM kern_outbox_messages " +
        "WHERE dispatched_at IS NOT NULL AND dispatched_at <= now() - make_interval(secs => @maxAgeSeconds);";

    private const string _pruneClientClockSql =
        "DELETE FROM kern_outbox_messages " +
        "WHERE dispatched_at IS NOT NULL AND dispatched_at <= @now - make_interval(secs => @maxAgeSeconds);";

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly KernOutboxOptions _options;
    private int _disposed;
    private int _schemaEnsured;

    public PostgresOutboxStore(
        string connectionString,
        TimeProvider timeProvider,
        bool useClientClock = false,
        KernOutboxOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        KernPostgresValidator.Validate(new KernPostgresOptions
        {
            ConnectionString = connectionString,
        });

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
        _options = options ?? new KernOutboxOptions();
    }

    public string DriverName => "postgres";

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _schemaEnsured) != 0)
        {
            return;
        }

        await PostgresOutboxSchema.EnsureAsync(_dataSource, cancellationToken);
        Volatile.Write(ref _schemaEnsured, 1);
    }

    public async Task<OutboxEnqueueResult> InsertAsync(
        OutboxEnqueueRequest request,
        DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        KernOutboxValidator.ValidateEnqueueRequest(request, _options);

        NpgsqlTransaction? npgsqlTransaction = null;
        if (transaction is not null)
        {
            npgsqlTransaction = transaction as NpgsqlTransaction
                ?? throw new ArgumentException(
                    $"PostgresOutboxStore requires an {nameof(NpgsqlTransaction)} when a transaction is provided.",
                    nameof(transaction));

            if (npgsqlTransaction.Connection is null)
            {
                throw new InvalidOperationException("The provided NpgsqlTransaction is no longer bound to an open connection.");
            }
        }

        // Ensure schema on an independent connection so caller transactions are never aborted by DDL.
        await EnsureSchemaAsync(cancellationToken);

        double delaySeconds = ToNonNegativeSeconds(request.Delay ?? TimeSpan.Zero);
        string sql = _useClientClock ? _insertClientClockSql : _insertDbClockSql;

        if (npgsqlTransaction is not null)
        {
            return await ExecuteInsertAsync(
                sql,
                npgsqlTransaction.Connection!,
                npgsqlTransaction,
                request,
                delaySeconds,
                cancellationToken);
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        return await ExecuteInsertAsync(sql, connection, transaction: null, request, delaySeconds, cancellationToken);
    }

    public async Task<IReadOnlyList<OutboxClaimedMessage>> ClaimBatchAsync(
        int batchSize,
        TimeSpan leaseDuration,
        string workerId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        if (batchSize <= 0)
        {
            return [];
        }

        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _claimBatchClientClockSql : _claimBatchDbClockSql,
            connection);
        command.Parameters.Add("batchSize", NpgsqlDbType.Integer).Value = batchSize;
        command.Parameters.Add("leaseSeconds", NpgsqlDbType.Double).Value = leaseDuration.TotalSeconds;
        command.Parameters.Add("workerId", NpgsqlDbType.Text).Value = workerId;
        AddClockParameter(command);

        List<OutboxClaimedMessage> claimed = [];
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                string? dedupKey = await reader.IsDBNullAsync(3, cancellationToken)
                    ? null
                    : reader.GetString(3);

                claimed.Add(new OutboxClaimedMessage(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    dedupKey,
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetGuid(6),
                    await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken),
                    await reader.GetFieldValueAsync<DateTimeOffset>(8, cancellationToken)));
            }
        }

        // UPDATE ... RETURNING does not preserve the CTE's ORDER BY order.
        claimed.Sort(static (left, right) => left.Id.CompareTo(right.Id));
        return claimed;
    }

    public async Task<bool> AckAsync(long id, Guid leaseToken, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_useClientClock ? _ackClientClockSql : _ackDbClockSql, connection);
        command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = id;
        command.Parameters.Add("leaseToken", NpgsqlDbType.Uuid).Value = leaseToken;
        AddClockParameter(command);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> FailAsync(
        long id,
        Guid leaseToken,
        string errorType,
        string? errorMessage,
        TimeSpan retryDelay,
        bool deadLetter,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorType);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);

        await EnsureSchemaAsync(cancellationToken);

        string sql = deadLetter
            ? (_useClientClock ? _failDeadLetterClientClockSql : _failDeadLetterDbClockSql)
            : (_useClientClock ? _failRetryClientClockSql : _failRetryDbClockSql);

        string safeErrorType = KernOutboxValidator.Truncate(errorType, KernOutboxValidator.MaxErrorTypeLength);
        string? safeErrorMessage = errorMessage is null
            ? null
            : KernOutboxValidator.Truncate(errorMessage, KernOutboxValidator.MaxErrorMessageLength);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.Add("id", NpgsqlDbType.Bigint).Value = id;
        command.Parameters.Add("leaseToken", NpgsqlDbType.Uuid).Value = leaseToken;
        command.Parameters.Add("errorType", NpgsqlDbType.Text).Value = safeErrorType;
        command.Parameters.Add("errorMessage", NpgsqlDbType.Text).Value = (object?)safeErrorMessage ?? DBNull.Value;
        if (!deadLetter)
        {
            command.Parameters.Add("retrySeconds", NpgsqlDbType.Double).Value = ToNonNegativeSeconds(retryDelay);
        }

        AddClockParameter(command);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<OutboxStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _getStatsClientClockSql : _getStatsDbClockSql,
            connection);
        AddClockParameter(command);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new OutboxStats(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4));
    }

    public async Task<int> PruneDispatchedAsync(TimeSpan maxAge, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAge, TimeSpan.Zero);

        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            _useClientClock ? _pruneClientClockSql : _pruneDbClockSql,
            connection);
        command.Parameters.Add("maxAgeSeconds", NpgsqlDbType.Double).Value = ToNonNegativeSeconds(maxAge);
        AddClockParameter(command);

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

    private async Task<OutboxEnqueueResult> ExecuteInsertAsync(
        string sql,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        OutboxEnqueueRequest request,
        double delaySeconds,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction);
        command.Parameters.Add("kind", NpgsqlDbType.Text).Value = request.Kind;
        command.Parameters.Add("payload", NpgsqlDbType.Jsonb).Value = request.PayloadJson;
        command.Parameters.Add("dedupKey", NpgsqlDbType.Text).Value = (object?)request.DedupKey ?? DBNull.Value;
        command.Parameters.Add("maxAttempts", NpgsqlDbType.Integer).Value = request.MaxAttempts;
        command.Parameters.Add("delaySeconds", NpgsqlDbType.Double).Value = delaySeconds;
        AddClockParameter(command);

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is long id
            ? new OutboxEnqueueResult(true, id)
            : new OutboxEnqueueResult(false, null);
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
