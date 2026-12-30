using Npgsql;
using NpgsqlTypes;

namespace Kern.Jobs.Scheduling;

public sealed class PostgresScheduleStore : IScheduleStore, IAsyncDisposable
{
    private const string _selectServerNowSql = "SELECT now();";

    private const string _selectExistingForUpdateSql = """
        SELECT name, cron_expression, time_zone, next_run_at
        FROM kern_schedules
        WHERE name = ANY(@names)
        ORDER BY name ASC
        FOR UPDATE;
        """;

    private const string _insertScheduleSql = """
        INSERT INTO kern_schedules (
            name, cron_expression, time_zone, job_type, queue,
            next_run_at, last_run_at, last_enqueued_job_id, updated_at
        )
        VALUES (
            @name, @cronExpression, @timeZone, @jobType, @queue,
            @nextRunAt, NULL, NULL, @updatedAt
        )
        ON CONFLICT (name) DO NOTHING;
        """;

    private const string _updateScheduleSql = """
        UPDATE kern_schedules
        SET cron_expression = @cronExpression,
            time_zone = @timeZone,
            job_type = @jobType,
            queue = @queue,
            next_run_at = @nextRunAt,
            updated_at = @updatedAt
        WHERE name = @name;
        """;

    private const string _claimDueSql = """
        SELECT name, next_run_at
        FROM kern_schedules
        WHERE name = ANY(@names)
          AND next_run_at IS NOT NULL
          AND next_run_at <= @now
        ORDER BY next_run_at ASC, name ASC
        FOR UPDATE SKIP LOCKED
        LIMIT @limit;
        """;

    private const string _advanceClaimedSql = """
        UPDATE kern_schedules
        SET last_run_at = @lastRunAt,
            next_run_at = @nextRunAt,
            updated_at = @updatedAt
        WHERE name = @name;
        """;

    private const string _recordRunSql = """
        UPDATE kern_schedules
        SET last_run_at = GREATEST(COALESCE(last_run_at, @runAt), @runAt),
            last_enqueued_job_id = @jobId,
            updated_at = @updatedAt
        WHERE name = @name;
        """;

    private const string _getByNameSql = """
        SELECT name, cron_expression, time_zone, job_type, queue,
               next_run_at, last_run_at, last_enqueued_job_id, updated_at
        FROM kern_schedules
        WHERE name = @name;
        """;

    private const string _listAllSql = """
        SELECT name, cron_expression, time_zone, job_type, queue,
               next_run_at, last_run_at, last_enqueued_job_id, updated_at
        FROM kern_schedules
        ORDER BY name ASC;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;

    public PostgresScheduleStore(
        string connectionString,
        TimeProvider timeProvider,
        bool useClientClock = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) =>
        PostgresScheduleSchema.EnsureAsync(_dataSource, cancellationToken);

    public async Task SyncSchedulesAsync(
        IReadOnlyList<ScheduleDefinition> schedules,
        Func<string, DateTimeOffset, DateTimeOffset?> computeNextRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        ArgumentNullException.ThrowIfNull(computeNextRun);

        if (schedules.Count == 0)
        {
            return;
        }

        string[] names = new string[schedules.Count];
        for (int i = 0; i < schedules.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(schedules[i]);
            names[i] = schedules[i].Name;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        DateTimeOffset now = await GetAuthoritativeNowAsync(connection, transaction, cancellationToken);

        Dictionary<string, ExistingScheduleRow> existing = new(StringComparer.Ordinal);
        await using (NpgsqlCommand selectCommand = new(_selectExistingForUpdateSql, connection, transaction))
        {
            selectCommand.Parameters.Add("names", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = names;
            await using NpgsqlDataReader reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string rowName = reader.GetString(0);
                DateTimeOffset? nextRunAt = await reader.IsDBNullAsync(3, cancellationToken)
                    ? null
                    : await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken);
                existing[rowName] = new ExistingScheduleRow(
                    reader.GetString(1),
                    reader.GetString(2),
                    nextRunAt);
            }
        }

        foreach (ScheduleDefinition definition in schedules)
        {
            if (existing.TryGetValue(definition.Name, out ExistingScheduleRow? row))
            {
                bool scheduleChanged =
                    !string.Equals(row.CronExpression, definition.CronExpression, StringComparison.Ordinal) ||
                    !string.Equals(row.TimeZone, definition.TimeZone, StringComparison.Ordinal);

                DateTimeOffset? nextRunAt = scheduleChanged || row.NextRunAt is null
                    ? computeNextRun(definition.Name, now)
                    : row.NextRunAt;

                await using NpgsqlCommand updateCommand = new(_updateScheduleSql, connection, transaction);
                updateCommand.Parameters.AddWithValue("name", definition.Name);
                updateCommand.Parameters.AddWithValue("cronExpression", definition.CronExpression);
                updateCommand.Parameters.AddWithValue("timeZone", definition.TimeZone);
                updateCommand.Parameters.AddWithValue("jobType", definition.JobType);
                updateCommand.Parameters.AddWithValue("queue", definition.Queue);
                updateCommand.Parameters.Add("nextRunAt", NpgsqlDbType.TimestampTz).Value =
                    nextRunAt.HasValue ? nextRunAt.Value : DBNull.Value;
                updateCommand.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = now;
                await updateCommand.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                DateTimeOffset? nextRunAt = computeNextRun(definition.Name, now);

                await using NpgsqlCommand insertCommand = new(_insertScheduleSql, connection, transaction);
                insertCommand.Parameters.AddWithValue("name", definition.Name);
                insertCommand.Parameters.AddWithValue("cronExpression", definition.CronExpression);
                insertCommand.Parameters.AddWithValue("timeZone", definition.TimeZone);
                insertCommand.Parameters.AddWithValue("jobType", definition.JobType);
                insertCommand.Parameters.AddWithValue("queue", definition.Queue);
                insertCommand.Parameters.Add("nextRunAt", NpgsqlDbType.TimestampTz).Value =
                    nextRunAt.HasValue ? nextRunAt.Value : DBNull.Value;
                insertCommand.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = now;
                await insertCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ClaimedScheduleSlot>> ClaimDueAsync(
        IReadOnlyList<string> scheduleNames,
        int maxBatchSize,
        Func<string, DateTimeOffset, DateTimeOffset?> computeNextRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduleNames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchSize);
        ArgumentNullException.ThrowIfNull(computeNextRun);

        if (scheduleNames.Count == 0)
        {
            return [];
        }

        string[] names = scheduleNames as string[] ?? [.. scheduleNames];

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        DateTimeOffset now = await GetAuthoritativeNowAsync(connection, transaction, cancellationToken);

        List<(string Name, DateTimeOffset ScheduledFor)> dueRows = [];
        await using (NpgsqlCommand claimCommand = new(_claimDueSql, connection, transaction))
        {
            claimCommand.Parameters.Add("names", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = names;
            claimCommand.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = now;
            claimCommand.Parameters.AddWithValue("limit", maxBatchSize);

            await using NpgsqlDataReader reader = await claimCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                DateTimeOffset scheduledFor = await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken);
                dueRows.Add((reader.GetString(0), scheduledFor));
            }
        }

        if (dueRows.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return [];
        }

        List<ClaimedScheduleSlot> claimed = new(dueRows.Count);
        foreach ((string name, DateTimeOffset scheduledFor) in dueRows)
        {
            DateTimeOffset? nextRunAt = computeNextRun(name, now);

            await using NpgsqlCommand advanceCommand = new(_advanceClaimedSql, connection, transaction);
            advanceCommand.Parameters.AddWithValue("name", name);
            advanceCommand.Parameters.Add("lastRunAt", NpgsqlDbType.TimestampTz).Value = scheduledFor;
            advanceCommand.Parameters.Add("nextRunAt", NpgsqlDbType.TimestampTz).Value =
                nextRunAt.HasValue ? nextRunAt.Value : DBNull.Value;
            advanceCommand.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = now;
            await advanceCommand.ExecuteNonQueryAsync(cancellationToken);

            claimed.Add(new ClaimedScheduleSlot(name, scheduledFor, nextRunAt));
        }

        await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    public async Task RecordRunAsync(
        string name,
        DateTimeOffset runAt,
        long? jobId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        DateTimeOffset now = await GetAuthoritativeNowAsync(connection, transaction: null, cancellationToken);

        await using NpgsqlCommand command = new(_recordRunSql, connection);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.Add("runAt", NpgsqlDbType.TimestampTz).Value = runAt;
        command.Parameters.Add("jobId", NpgsqlDbType.Bigint).Value = jobId.HasValue ? jobId.Value : DBNull.Value;
        command.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = now;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ScheduleState?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_getByNameSql, connection);
        command.Parameters.AddWithValue("name", name);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadState(reader) : null;
    }

    public async Task<IReadOnlyList<ScheduleState>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_listAllSql, connection);

        List<ScheduleState> states = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            states.Add(ReadState(reader));
        }

        return states;
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    private async Task<DateTimeOffset> GetAuthoritativeNowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (_useClientClock)
        {
            return _timeProvider.GetUtcNow();
        }

        await using NpgsqlCommand command = new(_selectServerNowSql, connection, transaction);
        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DateTimeOffset dto
            ? dto
            : result is DateTime dt
                ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc))
                : _timeProvider.GetUtcNow();
    }

    private static ScheduleState ReadState(NpgsqlDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.GetFieldValue<DateTimeOffset>(8));

    private sealed record ExistingScheduleRow(
        string CronExpression,
        string TimeZone,
        DateTimeOffset? NextRunAt);
}
