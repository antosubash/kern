using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Jobs.Scheduling;

public sealed class PostgresScheduleStore : IScheduleStore, IAsyncDisposable
{
    private const string _selectServerNowSql = "SELECT now();";

    private const string _selectExistingForUpdateSql = """
        SELECT name, cron_expression, time_zone, job_type, queue, next_run_at
        FROM kern_schedules
        WHERE name = ANY(@names)
        ORDER BY name ASC
        FOR UPDATE;
        """;

    private const string _bulkUpsertSchedulesSql = """
        INSERT INTO kern_schedules (
            name, cron_expression, time_zone, job_type, queue,
            next_run_at, last_run_at, last_enqueued_job_id, updated_at
        )
        SELECT
            v.name, v.cron_expression, v.time_zone, v.job_type, v.queue,
            v.next_run_at, NULL, NULL, @updatedAt
        FROM unnest(
            @names, @cronExpressions, @timeZones, @jobTypes, @queues, @nextRunAts
        ) AS v(name, cron_expression, time_zone, job_type, queue, next_run_at)
        ON CONFLICT (name) DO UPDATE
        SET cron_expression = EXCLUDED.cron_expression,
            time_zone = EXCLUDED.time_zone,
            job_type = EXCLUDED.job_type,
            queue = EXCLUDED.queue,
            next_run_at = EXCLUDED.next_run_at,
            updated_at = EXCLUDED.updated_at;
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

    private const string _bulkAdvanceClaimedSql = """
        UPDATE kern_schedules AS s
        SET last_run_at = v.last_run_at,
            next_run_at = v.next_run_at,
            updated_at = @updatedAt
        FROM unnest(@names, @lastRunAts, @nextRunAts) AS v(name, last_run_at, next_run_at)
        WHERE s.name = v.name;
        """;

    private const string _recordRunServerClockSql = """
        UPDATE kern_schedules
        SET last_run_at = GREATEST(COALESCE(last_run_at, @runAt), @runAt),
            last_enqueued_job_id = @jobId,
            updated_at = now()
        WHERE name = @name;
        """;

    private const string _recordRunClientClockSql = """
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

        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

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
                DateTimeOffset? nextRunAt = await reader.IsDBNullAsync(5, cancellationToken)
                    ? null
                    : await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken);
                existing[rowName] = new ExistingScheduleRow(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    nextRunAt);
            }
        }

        List<string> upsertNames = [];
        List<string> upsertCrons = [];
        List<string> upsertTimeZones = [];
        List<string> upsertJobTypes = [];
        List<string> upsertQueues = [];
        List<DateTimeOffset?> upsertNextRuns = [];

        foreach (ScheduleDefinition definition in schedules)
        {
            if (existing.TryGetValue(definition.Name, out ExistingScheduleRow? row))
            {
                bool scheduleChanged =
                    !string.Equals(row.CronExpression, definition.CronExpression, StringComparison.Ordinal) ||
                    !string.Equals(row.TimeZone, definition.TimeZone, StringComparison.Ordinal);

                bool metadataChanged =
                    !string.Equals(row.JobType, definition.JobType, StringComparison.Ordinal) ||
                    !string.Equals(row.Queue, definition.Queue, StringComparison.Ordinal);

                if (!scheduleChanged && !metadataChanged && row.NextRunAt is not null)
                {
                    continue;
                }

                DateTimeOffset? nextRunAt = scheduleChanged || row.NextRunAt is null
                    ? computeNextRun(definition.Name, now)
                    : row.NextRunAt;

                upsertNames.Add(definition.Name);
                upsertCrons.Add(definition.CronExpression);
                upsertTimeZones.Add(definition.TimeZone);
                upsertJobTypes.Add(definition.JobType);
                upsertQueues.Add(definition.Queue);
                upsertNextRuns.Add(nextRunAt);
            }
            else
            {
                upsertNames.Add(definition.Name);
                upsertCrons.Add(definition.CronExpression);
                upsertTimeZones.Add(definition.TimeZone);
                upsertJobTypes.Add(definition.JobType);
                upsertQueues.Add(definition.Queue);
                upsertNextRuns.Add(computeNextRun(definition.Name, now));
            }
        }

        if (upsertNames.Count > 0)
        {
            await using NpgsqlCommand upsertCommand = new(_bulkUpsertSchedulesSql, connection, transaction);
            upsertCommand.Parameters.Add("names", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = upsertNames.ToArray();
            upsertCommand.Parameters.Add("cronExpressions", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = upsertCrons.ToArray();
            upsertCommand.Parameters.Add("timeZones", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = upsertTimeZones.ToArray();
            upsertCommand.Parameters.Add("jobTypes", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = upsertJobTypes.ToArray();
            upsertCommand.Parameters.Add("queues", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = upsertQueues.ToArray();
            upsertCommand.Parameters.Add("nextRunAts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz).Value = upsertNextRuns.ToArray();
            upsertCommand.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = now;
            await upsertCommand.ExecuteNonQueryAsync(cancellationToken);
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

        int count = dueRows.Count;
        string[] claimedNames = new string[count];
        DateTimeOffset[] lastRunAts = new DateTimeOffset[count];
        DateTimeOffset?[] nextRunAts = new DateTimeOffset?[count];
        ClaimedScheduleSlot[] claimed = new ClaimedScheduleSlot[count];

        for (int i = 0; i < count; i++)
        {
            (string name, DateTimeOffset scheduledFor) = dueRows[i];
            DateTimeOffset? nextRunAt = computeNextRun(name, now);

            claimedNames[i] = name;
            lastRunAts[i] = scheduledFor;
            nextRunAts[i] = nextRunAt;
            claimed[i] = new ClaimedScheduleSlot(name, scheduledFor, nextRunAt);
        }

        await using (NpgsqlCommand advanceCommand = new(_bulkAdvanceClaimedSql, connection, transaction))
        {
            advanceCommand.Parameters.Add("names", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = claimedNames;
            advanceCommand.Parameters.Add("lastRunAts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz).Value = lastRunAts;
            advanceCommand.Parameters.Add("nextRunAts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz).Value = nextRunAts;
            advanceCommand.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = now;
            await advanceCommand.ExecuteNonQueryAsync(cancellationToken);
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
        string sql = _useClientClock ? _recordRunClientClockSql : _recordRunServerClockSql;

#pragma warning disable CA2100 // Both branches are compile-time const SQL literals.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("name", name);
        command.Parameters.Add("runAt", NpgsqlDbType.TimestampTz).Value = runAt;
        command.Parameters.Add("jobId", NpgsqlDbType.Bigint).Value = jobId.HasValue ? jobId.Value : DBNull.Value;
        if (_useClientClock)
        {
            command.Parameters.Add("updatedAt", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow();
        }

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
        string JobType,
        string Queue,
        DateTimeOffset? NextRunAt);
}
