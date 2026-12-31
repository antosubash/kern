using System.Text;
using System.Text.Json;
using Kern.Core.Audit;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Audit;

/// <summary>
/// Multi-node PostgreSQL <see cref="IAuditStore"/> backed by the append-only <c>kern_audit_events</c> table,
/// using authoritative database clocks (<c>now()</c>) in production and optional client <see cref="TimeProvider"/>
/// in tests (Rules 9 &amp; 13).
/// </summary>
public sealed class PostgresAuditStore : IAuditStore, IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly bool _ensureSchemaOnStart;
    private readonly bool _useClientClock;
    private readonly TimeProvider _timeProvider;
    private volatile bool _schemaEnsured;

    public PostgresAuditStore(
        string connectionString,
        bool ensureSchemaOnStart = true,
        bool useClientClock = false,
        TimeProvider? timeProvider = null)
        : this(
            NpgsqlDataSource.Create(
                string.IsNullOrWhiteSpace(connectionString)
                    ? throw new ArgumentException("Connection string must not be blank.", nameof(connectionString))
                    : connectionString),
            ownsDataSource: true,
            ensureSchemaOnStart,
            useClientClock,
            timeProvider)
    {
    }

    public PostgresAuditStore(
        NpgsqlDataSource dataSource,
        bool ensureSchemaOnStart = true,
        bool useClientClock = false,
        TimeProvider? timeProvider = null)
        : this(dataSource, ownsDataSource: false, ensureSchemaOnStart, useClientClock, timeProvider)
    {
    }

    private PostgresAuditStore(
        NpgsqlDataSource dataSource,
        bool ownsDataSource,
        bool ensureSchemaOnStart,
        bool useClientClock,
        TimeProvider? timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        _dataSource = dataSource;
        _ownsDataSource = ownsDataSource;
        _ensureSchemaOnStart = ensureSchemaOnStart;
        _useClientClock = useClientClock;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string DriverName => "postgres";

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        if (_schemaEnsured)
        {
            return;
        }

        await PostgresAuditSchema.EnsureAsync(_dataSource, cancellationToken);
        _schemaEnsured = true;
    }

    public async Task<AuditEvent> AppendAsync(AuditEventWrite record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await EnsureSchemaIfNeededAsync(cancellationToken);

        string metadataJson = JsonSerializer.Serialize(record.Metadata, _jsonOptions);
        string sql = _useClientClock
            ? """
              INSERT INTO kern_audit_events (
                  occurred_at, action, actor_type, actor_id_hash,
                  resource_type, resource_id_hash, resource_key,
                  outcome, trace_id, metadata_json
              )
              VALUES (
                  @occurred_at, @action, @actor_type, @actor_id_hash,
                  @resource_type, @resource_id_hash, @resource_key,
                  @outcome, @trace_id, @metadata_json
              )
              RETURNING id, occurred_at;
              """
            : """
              INSERT INTO kern_audit_events (
                  occurred_at, action, actor_type, actor_id_hash,
                  resource_type, resource_id_hash, resource_key,
                  outcome, trace_id, metadata_json
              )
              VALUES (
                  now(), @action, @actor_type, @actor_id_hash,
                  @resource_type, @resource_id_hash, @resource_key,
                  @outcome, @trace_id, @metadata_json
              )
              RETURNING id, occurred_at;
              """;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
#pragma warning disable CA2100 // SQL is selected between two compile-time constant INSERT templates.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100

        if (_useClientClock)
        {
            command.Parameters.AddWithValue("occurred_at", _timeProvider.GetUtcNow());
        }

        command.Parameters.AddWithValue("action", record.Action);
        command.Parameters.AddWithValue("actor_type", KernAuditRedactor.ToSnakeCase(record.ActorType));
        command.Parameters.AddWithValue("actor_id_hash", (object?)record.ActorIdHash ?? DBNull.Value);
        command.Parameters.AddWithValue("resource_type", (object?)record.ResourceType ?? DBNull.Value);
        command.Parameters.AddWithValue("resource_id_hash", (object?)record.ResourceIdHash ?? DBNull.Value);
        command.Parameters.AddWithValue("resource_key", (object?)record.ResourceKey ?? DBNull.Value);
        command.Parameters.AddWithValue("outcome", KernAuditRedactor.ToLowerString(record.Outcome));
        command.Parameters.AddWithValue("trace_id", (object?)record.TraceId ?? DBNull.Value);
        command.Parameters.Add("metadata_json", NpgsqlDbType.Jsonb).Value = metadataJson;

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        long id = reader.GetInt64(0);
        DateTimeOffset occurredAt = await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken);

        return new AuditEvent(
            id,
            occurredAt,
            record.Action,
            record.ActorType,
            record.ActorIdHash,
            record.ResourceType,
            record.ResourceIdHash,
            record.ResourceKey,
            record.Outcome,
            record.TraceId,
            new Dictionary<string, string>(record.Metadata, StringComparer.Ordinal));
    }

    public async Task<IReadOnlyList<AuditEvent>> AppendBatchAsync(
        IReadOnlyList<AuditEventWrite> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        if (records.Count == 0)
        {
            return [];
        }

        if (records.Count == 1)
        {
            return [await AppendAsync(records[0], cancellationToken)];
        }

        await EnsureSchemaIfNeededAsync(cancellationToken);

        int count = records.Count;
        string[] actions = new string[count];
        string[] actorTypes = new string[count];
        string?[] actorIdHashes = new string?[count];
        string?[] resourceTypes = new string?[count];
        string?[] resourceIdHashes = new string?[count];
        string?[] resourceKeys = new string?[count];
        string[] outcomes = new string[count];
        string?[] traceIds = new string?[count];
        string[] metadataJsons = new string[count];

        for (int i = 0; i < count; i++)
        {
            AuditEventWrite rec = records[i];
            ArgumentNullException.ThrowIfNull(rec);
            actions[i] = rec.Action;
            actorTypes[i] = KernAuditRedactor.ToSnakeCase(rec.ActorType);
            actorIdHashes[i] = rec.ActorIdHash;
            resourceTypes[i] = rec.ResourceType;
            resourceIdHashes[i] = rec.ResourceIdHash;
            resourceKeys[i] = rec.ResourceKey;
            outcomes[i] = KernAuditRedactor.ToLowerString(rec.Outcome);
            traceIds[i] = rec.TraceId;
            metadataJsons[i] = JsonSerializer.Serialize(rec.Metadata, _jsonOptions);
        }

        string sql = _useClientClock
            ? """
              INSERT INTO kern_audit_events (
                  occurred_at, action, actor_type, actor_id_hash,
                  resource_type, resource_id_hash, resource_key,
                  outcome, trace_id, metadata_json
              )
              SELECT
                  @occurred_at, u.action, u.actor_type, u.actor_id_hash,
                  u.resource_type, u.resource_id_hash, u.resource_key,
                  u.outcome, u.trace_id, u.metadata_json
              FROM unnest(
                  @actions, @actor_types, @actor_id_hashes,
                  @resource_types, @resource_id_hashes, @resource_keys,
                  @outcomes, @trace_ids, @metadata_jsons
              ) AS u(
                  action, actor_type, actor_id_hash,
                  resource_type, resource_id_hash, resource_key,
                  outcome, trace_id, metadata_json
              )
              RETURNING id, occurred_at;
              """
            : """
              INSERT INTO kern_audit_events (
                  occurred_at, action, actor_type, actor_id_hash,
                  resource_type, resource_id_hash, resource_key,
                  outcome, trace_id, metadata_json
              )
              SELECT
                  now(), u.action, u.actor_type, u.actor_id_hash,
                  u.resource_type, u.resource_id_hash, u.resource_key,
                  u.outcome, u.trace_id, u.metadata_json
              FROM unnest(
                  @actions, @actor_types, @actor_id_hashes,
                  @resource_types, @resource_id_hashes, @resource_keys,
                  @outcomes, @trace_ids, @metadata_jsons
              ) AS u(
                  action, actor_type, actor_id_hash,
                  resource_type, resource_id_hash, resource_key,
                  outcome, trace_id, metadata_json
              )
              RETURNING id, occurred_at;
              """;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
#pragma warning disable CA2100 // SQL is selected between two compile-time constant INSERT templates.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100

        if (_useClientClock)
        {
            command.Parameters.AddWithValue("occurred_at", _timeProvider.GetUtcNow());
        }

        command.Parameters.Add("actions", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = actions;
        command.Parameters.Add("actor_types", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = actorTypes;
        command.Parameters.Add("actor_id_hashes", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = actorIdHashes;
        command.Parameters.Add("resource_types", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = resourceTypes;
        command.Parameters.Add("resource_id_hashes", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = resourceIdHashes;
        command.Parameters.Add("resource_keys", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = resourceKeys;
        command.Parameters.Add("outcomes", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = outcomes;
        command.Parameters.Add("trace_ids", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = traceIds;
        command.Parameters.Add("metadata_jsons", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = metadataJsons;

        List<AuditEvent> results = new(count);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        int idx = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            long id = reader.GetInt64(0);
            DateTimeOffset occurredAt = await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken);
            AuditEventWrite rec = records[idx++];
            results.Add(new AuditEvent(
                id,
                occurredAt,
                rec.Action,
                rec.ActorType,
                rec.ActorIdHash,
                rec.ResourceType,
                rec.ResourceIdHash,
                rec.ResourceKey,
                rec.Outcome,
                rec.TraceId,
                new Dictionary<string, string>(rec.Metadata, StringComparer.Ordinal)));
        }

        return results;
    }

    public async Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        AuditQuery validated = KernAuditRedactor.ValidateQuery(query);

        await EnsureSchemaIfNeededAsync(cancellationToken);

        StringBuilder sql = new(
            """
            SELECT id, occurred_at, action, actor_type, actor_id_hash,
                   resource_type, resource_id_hash, resource_key,
                   outcome, trace_id, metadata_json
            FROM kern_audit_events
            WHERE 1 = 1
            """);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new();
        command.Connection = connection;

        if (validated.Action is not null)
        {
            sql.Append(" AND action = @action");
            command.Parameters.AddWithValue("action", validated.Action);
        }

        if (validated.ActorType.HasValue)
        {
            sql.Append(" AND actor_type = @actor_type");
            command.Parameters.AddWithValue("actor_type", KernAuditRedactor.ToSnakeCase(validated.ActorType.Value));
        }

        if (validated.ActorIdHash is not null)
        {
            sql.Append(" AND actor_id_hash = @actor_id_hash");
            command.Parameters.AddWithValue("actor_id_hash", validated.ActorIdHash);
        }

        if (validated.ResourceType is not null)
        {
            sql.Append(" AND resource_type = @resource_type");
            command.Parameters.AddWithValue("resource_type", validated.ResourceType);
        }

        if (validated.Outcome.HasValue)
        {
            sql.Append(" AND outcome = @outcome");
            command.Parameters.AddWithValue("outcome", KernAuditRedactor.ToLowerString(validated.Outcome.Value));
        }

        if (validated.From.HasValue)
        {
            sql.Append(" AND occurred_at >= @from");
            command.Parameters.AddWithValue("from", validated.From.Value);
        }

        if (validated.To.HasValue)
        {
            sql.Append(" AND occurred_at <= @to");
            command.Parameters.AddWithValue("to", validated.To.Value);
        }

        sql.Append(" ORDER BY occurred_at DESC, id DESC LIMIT @limit;");
        command.Parameters.AddWithValue("limit", validated.Limit);

#pragma warning disable CA2100 // Only constant filter clauses with parameterized values are appended.
        command.CommandText = sql.ToString();
#pragma warning restore CA2100

        List<AuditEvent> results = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string metadataRaw = reader.GetString(10);
            Dictionary<string, string> metadata =
                JsonSerializer.Deserialize<Dictionary<string, string>>(metadataRaw, _jsonOptions) ?? [];

            long id = reader.GetInt64(0);
            DateTimeOffset occurredAt = await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken);
            string action = reader.GetString(2);
            AuditActorType actorType = KernAuditRedactor.ParseActorType(reader.GetString(3));
            string? actorIdHash = await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetString(4);
            string? resourceType = await reader.IsDBNullAsync(5, cancellationToken) ? null : reader.GetString(5);
            string? resourceIdHash = await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetString(6);
            string? resourceKey = await reader.IsDBNullAsync(7, cancellationToken) ? null : reader.GetString(7);
            AuditOutcome outcome = ParseOutcomeOrDefault(reader.GetString(8));
            string? traceId = await reader.IsDBNullAsync(9, cancellationToken) ? null : reader.GetString(9);

            results.Add(new AuditEvent(
                id,
                occurredAt,
                action,
                actorType,
                actorIdHash,
                resourceType,
                resourceIdHash,
                resourceKey,
                outcome,
                traceId,
                metadata));
        }

        return results;
    }

    public async Task<long> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaIfNeededAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            "DELETE FROM kern_audit_events WHERE occurred_at < @older_than;",
            connection);
        command.Parameters.AddWithValue("older_than", olderThan);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AuditStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaIfNeededAsync(cancellationToken);

        string sql = _useClientClock
            ? """
              SELECT
                  (SELECT COUNT(*) FROM kern_audit_events),
                  recent.total_24h,
                  recent.denied_24h,
                  recent.failure_24h
              FROM (
                  SELECT
                      COUNT(*) AS total_24h,
                      COUNT(*) FILTER (WHERE outcome = 'denied') AS denied_24h,
                      COUNT(*) FILTER (WHERE outcome = 'failure') AS failure_24h
                  FROM kern_audit_events
                  WHERE occurred_at >= @cutoff
              ) AS recent;
              """
            : """
              SELECT
                  (SELECT COUNT(*) FROM kern_audit_events),
                  recent.total_24h,
                  recent.denied_24h,
                  recent.failure_24h
              FROM (
                  SELECT
                      COUNT(*) AS total_24h,
                      COUNT(*) FILTER (WHERE outcome = 'denied') AS denied_24h,
                      COUNT(*) FILTER (WHERE outcome = 'failure') AS failure_24h
                  FROM kern_audit_events
                  WHERE occurred_at >= now() - interval '24 hours'
              ) AS recent;
              """;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
#pragma warning disable CA2100 // SQL is selected between two compile-time constant SELECT templates.
        await using NpgsqlCommand command = new(sql, connection);
#pragma warning restore CA2100

        if (_useClientClock)
        {
            command.Parameters.AddWithValue("cutoff", _timeProvider.GetUtcNow().AddHours(-24));
        }

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        return new AuditStats(
            DriverName,
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3));
    }

    public ValueTask DisposeAsync() =>
        _ownsDataSource ? _dataSource.DisposeAsync() : ValueTask.CompletedTask;

    public void Dispose()
    {
        if (_ownsDataSource)
        {
            _dataSource.Dispose();
        }
    }

    private async Task EnsureSchemaIfNeededAsync(CancellationToken cancellationToken)
    {
        if (_ensureSchemaOnStart && !_schemaEnsured)
        {
            await EnsureSchemaAsync(cancellationToken);
        }
    }

    private static AuditOutcome ParseOutcomeOrDefault(string raw) =>
        KernAuditRedactor.TryParseOutcome(raw, out AuditOutcome parsed)
            ? parsed
            : AuditOutcome.Failure;
}
