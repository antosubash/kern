using System.Text.Json;
using Kern.Core.Idempotency;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Idempotency;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by flags; all values are strictly parameterized.
/// <summary>
/// Multi-node <see cref="IIdempotencyStore"/> backed by PostgreSQL with atomic fenced claims,
/// authoritative <c>now()</c> TTL expiration, and SHA-256 hashed scope keys (Rule 14).
/// </summary>
public sealed class PostgresIdempotencyStore : IIdempotencyStore, IAsyncDisposable, IDisposable
{
    private const int _maxClaimRetries = 3;

    private const string _tryInsertDbClockSql = """
        INSERT INTO kern_idempotency_keys (
            scope_hash, request_hash, status, owner_token, created_at, expires_at
        )
        VALUES (@scopeHash, @requestHash, 0, @ownerToken, now(), now() + @ttl)
        ON CONFLICT (scope_hash) DO UPDATE
        SET request_hash = EXCLUDED.request_hash,
            status = 0,
            owner_token = EXCLUDED.owner_token,
            status_code = NULL,
            content_type = NULL,
            headers_json = NULL,
            body = NULL,
            created_at = EXCLUDED.created_at,
            completed_at = NULL,
            expires_at = EXCLUDED.expires_at
        WHERE kern_idempotency_keys.expires_at <= now()
        RETURNING owner_token;
        """;

    private const string _tryInsertClientClockSql = """
        INSERT INTO kern_idempotency_keys (
            scope_hash, request_hash, status, owner_token, created_at, expires_at
        )
        VALUES (@scopeHash, @requestHash, 0, @ownerToken, @now, @expiresAt)
        ON CONFLICT (scope_hash) DO UPDATE
        SET request_hash = EXCLUDED.request_hash,
            status = 0,
            owner_token = EXCLUDED.owner_token,
            status_code = NULL,
            content_type = NULL,
            headers_json = NULL,
            body = NULL,
            created_at = EXCLUDED.created_at,
            completed_at = NULL,
            expires_at = EXCLUDED.expires_at
        WHERE kern_idempotency_keys.expires_at <= @now
        RETURNING owner_token;
        """;

    private const string _selectActiveDbClockSql = """
        SELECT request_hash, status, status_code, content_type, headers_json, body
        FROM kern_idempotency_keys
        WHERE scope_hash = @scopeHash
          AND expires_at > now();
        """;

    private const string _selectActiveClientClockSql = """
        SELECT request_hash, status, status_code, content_type, headers_json, body
        FROM kern_idempotency_keys
        WHERE scope_hash = @scopeHash
          AND expires_at > @now;
        """;

    private const string _completeDbClockSql = """
        UPDATE kern_idempotency_keys
        SET status = 1,
            status_code = @statusCode,
            content_type = @contentType,
            headers_json = @headersJson,
            body = @body,
            completed_at = now(),
            expires_at = now() + @ttl
        WHERE scope_hash = @scopeHash
          AND owner_token = @ownerToken
          AND request_hash = @requestHash
          AND status = 0
          AND expires_at > now();
        """;

    private const string _completeClientClockSql = """
        UPDATE kern_idempotency_keys
        SET status = 1,
            status_code = @statusCode,
            content_type = @contentType,
            headers_json = @headersJson,
            body = @body,
            completed_at = @now,
            expires_at = @expiresAt
        WHERE scope_hash = @scopeHash
          AND owner_token = @ownerToken
          AND request_hash = @requestHash
          AND status = 0
          AND expires_at > @now;
        """;

    private const string _releaseSql = """
        DELETE FROM kern_idempotency_keys
        WHERE scope_hash = @scopeHash
          AND owner_token = @ownerToken
          AND status = 0;
        """;

    private const string _pruneDbClockSql = """
        DELETE FROM kern_idempotency_keys
        WHERE expires_at <= now();
        """;

    private const string _pruneClientClockSql = """
        DELETE FROM kern_idempotency_keys
        WHERE expires_at <= @now;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresIdempotencyStore(
        string connectionString,
        TimeProvider timeProvider,
        bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string must not be null, empty, or whitespace.", nameof(connectionString));
        }

        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _useClientClock = useClientClock;
    }

    public string DriverName => "postgres";

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);
    }

    public async Task<IdempotencyClaimResult> TryClaimAsync(
        string scopeHash,
        string requestHash,
        Guid ownerToken,
        TimeSpan inFlightTimeout,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateRequestHash(requestHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);
        KernIdempotencyValidation.ValidateInFlightTimeout(inFlightTimeout);

        await EnsureInitializedAsync(cancellationToken);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);

        for (int attempt = 0; attempt < _maxClaimRetries; attempt++)
        {
            await using (NpgsqlCommand insertCommand = CreateTimedCommand(
                connection,
                _tryInsertDbClockSql,
                _tryInsertClientClockSql,
                inFlightTimeout,
                includeExpiryParam: true,
                ("scopeHash", NpgsqlDbType.Text, scopeHash),
                ("requestHash", NpgsqlDbType.Text, requestHash),
                ("ownerToken", NpgsqlDbType.Uuid, ownerToken)))
            {
                object? insertedOwner = await insertCommand.ExecuteScalarAsync(cancellationToken);
                if (insertedOwner is Guid)
                {
                    return IdempotencyClaimResult.Claimed(ownerToken);
                }
            }

            // Use a fresh statement snapshot under READ COMMITTED so concurrent inserts are always visible.
            await using NpgsqlCommand selectCommand = CreateTimedCommand(
                connection,
                _selectActiveDbClockSql,
                _selectActiveClientClockSql,
                ttl: null,
                includeExpiryParam: false,
                ("scopeHash", NpgsqlDbType.Text, scopeHash));

            await using NpgsqlDataReader reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                // Winner released or expired between INSERT and SELECT; retry claim.
                continue;
            }

            string storedRequestHash = reader.GetString(0);
            if (!string.Equals(storedRequestHash, requestHash, StringComparison.Ordinal))
            {
                return IdempotencyClaimResult.HashMismatch();
            }

            short status = reader.GetInt16(1);
            if (status == 0)
            {
                return IdempotencyClaimResult.InProgress();
            }

            int statusCode = reader.GetInt32(2);
            string? contentType = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetString(3);
            string headersJson = await reader.IsDBNullAsync(4, cancellationToken) ? "{}" : reader.GetString(4);
            byte[] body = await reader.IsDBNullAsync(5, cancellationToken)
                ? []
                : await reader.GetFieldValueAsync<byte[]>(5, cancellationToken);

            Dictionary<string, string[]> headers = DeserializeSafeHeaders(headersJson);
            return IdempotencyClaimResult.Completed(new IdempotencyRecord(statusCode, contentType, headers, body));
        }

        return IdempotencyClaimResult.InProgress();
    }

    public async Task<bool> CompleteAsync(
        string scopeHash,
        Guid ownerToken,
        string requestHash,
        IdempotencyRecord response,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);
        KernIdempotencyValidation.ValidateRequestHash(requestHash);
        ArgumentNullException.ThrowIfNull(response);
        KernIdempotencyValidation.ValidateTtl(ttl);

        await EnsureInitializedAsync(cancellationToken);

        IdempotencyRecord sanitized = KernIdempotencyValidation.CloneRecord(response);
        string headersJson = JsonSerializer.Serialize(sanitized.Headers);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = CreateTimedCommand(
            connection,
            _completeDbClockSql,
            _completeClientClockSql,
            ttl,
            includeExpiryParam: true,
            ("scopeHash", NpgsqlDbType.Text, scopeHash),
            ("ownerToken", NpgsqlDbType.Uuid, ownerToken),
            ("requestHash", NpgsqlDbType.Text, requestHash),
            ("statusCode", NpgsqlDbType.Integer, sanitized.StatusCode),
            ("contentType", NpgsqlDbType.Text, (object?)sanitized.ContentType ?? DBNull.Value),
            ("headersJson", NpgsqlDbType.Jsonb, headersJson),
            ("body", NpgsqlDbType.Bytea, sanitized.Body));

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> ReleaseAsync(
        string scopeHash,
        Guid ownerToken,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernIdempotencyValidation.ValidateScopeHash(scopeHash);
        KernIdempotencyValidation.ValidateOwnerToken(ownerToken);

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_releaseSql, connection);
        command.Parameters.Add(new NpgsqlParameter("scopeHash", NpgsqlDbType.Text) { Value = scopeHash });
        command.Parameters.Add(new NpgsqlParameter("ownerToken", NpgsqlDbType.Uuid) { Value = ownerToken });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = CreateTimedCommand(
            connection,
            _pruneDbClockSql,
            _pruneClientClockSql,
            ttl: null,
            includeExpiryParam: false);

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _dataSource.Dispose();
        }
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

        await PostgresIdempotencySchema.EnsureAsync(_dataSource, cancellationToken);
        _schemaEnsured = true;
    }

    private NpgsqlCommand CreateTimedCommand(
        NpgsqlConnection connection,
        string dbClockSql,
        string clientClockSql,
        TimeSpan? ttl,
        bool includeExpiryParam,
        params (string Name, NpgsqlDbType Type, object Value)[] parameters)
    {
        NpgsqlCommand command = new(_useClientClock ? clientClockSql : dbClockSql, connection);
        try
        {
            foreach ((string paramName, NpgsqlDbType dbType, object value) in parameters)
            {
                command.Parameters.Add(new NpgsqlParameter(paramName, dbType) { Value = value });
            }

            if (_useClientClock)
            {
                DateTimeOffset now = _timeProvider.GetUtcNow().ToUniversalTime();
                command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });
                if (includeExpiryParam)
                {
                    command.Parameters.Add(new NpgsqlParameter("expiresAt", NpgsqlDbType.TimestampTz)
                    {
                        Value = now.Add(ttl!.Value),
                    });
                }
            }
            else if (includeExpiryParam)
            {
                command.Parameters.Add(new NpgsqlParameter("ttl", NpgsqlDbType.Interval) { Value = ttl!.Value });
            }

            return command;
        }
        catch
        {
            command.Dispose();
            throw;
        }
    }

    private static Dictionary<string, string[]> DeserializeSafeHeaders(string headersJson)
    {
        Dictionary<string, string[]>? parsed = JsonSerializer.Deserialize<Dictionary<string, string[]>>(headersJson);
        if (parsed is null || parsed.Count == 0)
        {
            return new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, string[]> safe = new(parsed.Count, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string[]> header in parsed)
        {
            if (KernIdempotencyValidation.IsForbiddenResponseHeader(header.Key))
            {
                continue;
            }

            safe[header.Key] = header.Value;
        }

        return safe;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
