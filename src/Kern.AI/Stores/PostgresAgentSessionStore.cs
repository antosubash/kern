using Kern.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kern.AI.Stores;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by boolean flags; user values are strictly parameterized.
public sealed class PostgresAgentSessionStore : IAgentSessionStore, IAsyncDisposable
{
    private const string _selectSessionSql = """
        SELECT session_id, agent_name, state::text, version, created_at, updated_at
        FROM kern_agent_sessions
        WHERE session_id = @id;
        """;

    private const string _selectVersionSql = """
        SELECT version
        FROM kern_agent_sessions
        WHERE session_id = @id;
        """;

    private const string _insertSessionDbClockSql = """
        INSERT INTO kern_agent_sessions (session_id, agent_name, state, version, created_at, updated_at)
        VALUES (@id, @agent, @state::json, 1, now(), now())
        ON CONFLICT (session_id) DO NOTHING
        RETURNING version;
        """;

    private const string _insertSessionClientClockSql = """
        INSERT INTO kern_agent_sessions (session_id, agent_name, state, version, created_at, updated_at)
        VALUES (@id, @agent, @state::json, 1, @now, @now)
        ON CONFLICT (session_id) DO NOTHING
        RETURNING version;
        """;

    private const string _updateSessionDbClockSql = """
        UPDATE kern_agent_sessions
        SET agent_name = @agent,
            state = @state::json,
            version = version + 1,
            updated_at = now()
        WHERE session_id = @id AND version = @expected
        RETURNING version;
        """;

    private const string _updateSessionClientClockSql = """
        UPDATE kern_agent_sessions
        SET agent_name = @agent,
            state = @state::json,
            version = version + 1,
            updated_at = @now
        WHERE session_id = @id AND version = @expected
        RETURNING version;
        """;

    private const string _listSessionsAllSql = """
        SELECT session_id, agent_name, version, created_at, updated_at
        FROM kern_agent_sessions
        ORDER BY updated_at DESC, session_id ASC
        LIMIT @limit;
        """;

    private const string _listSessionsByAgentSql = """
        SELECT session_id, agent_name, version, created_at, updated_at
        FROM kern_agent_sessions
        WHERE agent_name = @agent
        ORDER BY updated_at DESC, session_id ASC
        LIMIT @limit;
        """;

    private const string _deleteSessionSql = """
        DELETE FROM kern_agent_sessions
        WHERE session_id = @id;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresAgentSessionStore(string connectionString, TimeProvider timeProvider, bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);
    }

    public async Task<AgentSessionRecord?> GetAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = Command(
            connection,
            _selectSessionSql,
            ("id", NpgsqlDbType.Text, sessionId));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AgentSessionRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken),
            await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken));
    }

    public async Task<AgentSessionSaveResult> SaveAsync(
        string sessionId,
        string agentName,
        string stateJson,
        int expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateJson);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        if (expectedVersion == 0)
        {
            await using NpgsqlCommand insert = ClockedCommand(
                connection,
                _insertSessionDbClockSql,
                _insertSessionClientClockSql,
                ("id", NpgsqlDbType.Text, sessionId),
                ("agent", NpgsqlDbType.Text, agentName),
                ("state", NpgsqlDbType.Json, stateJson));

            if (await insert.ExecuteScalarAsync(cancellationToken) is int insertedVersion)
            {
                return new AgentSessionSaveResult(Saved: true, Version: insertedVersion, Conflict: false);
            }
        }
        else
        {
            await using NpgsqlCommand update = ClockedCommand(
                connection,
                _updateSessionDbClockSql,
                _updateSessionClientClockSql,
                ("id", NpgsqlDbType.Text, sessionId),
                ("agent", NpgsqlDbType.Text, agentName),
                ("state", NpgsqlDbType.Json, stateJson),
                ("expected", NpgsqlDbType.Integer, expectedVersion));

            if (await update.ExecuteScalarAsync(cancellationToken) is int updatedVersion)
            {
                return new AgentSessionSaveResult(Saved: true, Version: updatedVersion, Conflict: false);
            }
        }

        int existingVersion = await ReadCurrentVersionAsync(connection, sessionId, cancellationToken);
        return new AgentSessionSaveResult(Saved: false, Version: existingVersion, Conflict: true);
    }

    public async Task<IReadOnlyList<AgentSessionSummary>> ListAsync(
        string? agentName = null,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (agentName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = agentName is null
            ? Command(
                connection,
                _listSessionsAllSql,
                ("limit", NpgsqlDbType.Integer, limit))
            : Command(
                connection,
                _listSessionsByAgentSql,
                ("agent", NpgsqlDbType.Text, agentName),
                ("limit", NpgsqlDbType.Integer, limit));

        List<AgentSessionSummary> summaries = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            summaries.Add(new AgentSessionSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken),
                await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken)));
        }

        return summaries;
    }

    public async Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = Command(
            connection,
            _deleteSessionSql,
            ("id", NpgsqlDbType.Text, sessionId));

        int affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected > 0;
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

        await PostgresAgentSessionSchema.EnsureAsync(_dataSource, cancellationToken);
        _schemaEnsured = true;
    }

    private static async Task<int> ReadCurrentVersionAsync(
        NpgsqlConnection connection,
        string sessionId,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = Command(
            connection,
            _selectVersionSql,
            ("id", NpgsqlDbType.Text, sessionId));

        return await command.ExecuteScalarAsync(cancellationToken) is int version ? version : 0;
    }

    private NpgsqlCommand ClockedCommand(
        NpgsqlConnection connection,
        string dbClockSql,
        string clientClockSql,
        params ReadOnlySpan<(string Name, NpgsqlDbType Type, object Value)> parameters)
    {
        NpgsqlCommand command = Command(connection, _useClientClock ? clientClockSql : dbClockSql, parameters);
        if (_useClientClock)
        {
            command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = _timeProvider.GetUtcNow().ToUniversalTime();
        }

        return command;
    }

    private static NpgsqlCommand Command(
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
