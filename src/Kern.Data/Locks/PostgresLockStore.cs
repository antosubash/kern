using Kern.Core.Locks;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Locks;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by flags; all values are strictly parameterized.
/// <summary>
/// Multi-node <see cref="ILockStore"/> backed by PostgreSQL with atomic fenced leases,
/// authoritative <c>now()</c> clock evaluation, and retained rows so fencing tokens strictly increase forever.
/// </summary>
public sealed class PostgresLockStore : ILockStore, IAsyncDisposable, IDisposable
{
    private const string _tryAcquireDbClockSql = """
        INSERT INTO kern_locks (name, owner_token, fencing_token, acquired_at, expires_at)
        VALUES (@name, @ownerToken, 1, now(), now() + @ttl)
        ON CONFLICT (name) DO UPDATE
        SET owner_token = EXCLUDED.owner_token,
            fencing_token = kern_locks.fencing_token + 1,
            acquired_at = EXCLUDED.acquired_at,
            expires_at = EXCLUDED.expires_at
        WHERE kern_locks.expires_at <= now()
        RETURNING fencing_token, expires_at;
        """;

    private const string _tryAcquireClientClockSql = """
        INSERT INTO kern_locks (name, owner_token, fencing_token, acquired_at, expires_at)
        VALUES (@name, @ownerToken, 1, @now, @expiresAt)
        ON CONFLICT (name) DO UPDATE
        SET owner_token = EXCLUDED.owner_token,
            fencing_token = kern_locks.fencing_token + 1,
            acquired_at = EXCLUDED.acquired_at,
            expires_at = EXCLUDED.expires_at
        WHERE kern_locks.expires_at <= @now
        RETURNING fencing_token, expires_at;
        """;

    private const string _renewDbClockSql = """
        UPDATE kern_locks
        SET expires_at = now() + @ttl
        WHERE name = @name
          AND owner_token = @ownerToken
          AND fencing_token = @fencingToken
          AND expires_at > now()
        RETURNING fencing_token, expires_at;
        """;

    private const string _renewClientClockSql = """
        UPDATE kern_locks
        SET expires_at = @expiresAt
        WHERE name = @name
          AND owner_token = @ownerToken
          AND fencing_token = @fencingToken
          AND expires_at > @now
        RETURNING fencing_token, expires_at;
        """;

    private const string _releaseDbClockSql = """
        UPDATE kern_locks
        SET expires_at = to_timestamp(0)
        WHERE name = @name
          AND owner_token = @ownerToken
          AND fencing_token = @fencingToken
          AND expires_at > now();
        """;

    private const string _releaseClientClockSql = """
        UPDATE kern_locks
        SET expires_at = to_timestamp(0)
        WHERE name = @name
          AND owner_token = @ownerToken
          AND fencing_token = @fencingToken
          AND expires_at > @now;
        """;

    private const string _forceReleaseDbClockSql = """
        UPDATE kern_locks
        SET expires_at = to_timestamp(0)
        WHERE name = @name
          AND expires_at > now();
        """;

    private const string _forceReleaseClientClockSql = """
        UPDATE kern_locks
        SET expires_at = to_timestamp(0)
        WHERE name = @name
          AND expires_at > @now;
        """;

    private const string _listActiveDbClockSql = """
        SELECT name, owner_token, fencing_token, acquired_at, expires_at
        FROM kern_locks
        WHERE expires_at > now()
        ORDER BY expires_at DESC, fencing_token DESC
        LIMIT @limit;
        """;

    private const string _listActiveClientClockSql = """
        SELECT name, owner_token, fencing_token, acquired_at, expires_at
        FROM kern_locks
        WHERE expires_at > @now
        ORDER BY expires_at DESC, fencing_token DESC
        LIMIT @limit;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresLockStore(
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

    public async Task<LockAcquireResult> TryAcquireAsync(
        string name,
        Guid ownerToken,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernLockValidation.ValidateName(name);
        KernLockValidation.ValidateTtl(ttl);

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = CreateTimedCommand(
            connection,
            _tryAcquireDbClockSql,
            _tryAcquireClientClockSql,
            ttl,
            includeExpiryParam: true,
            ("name", NpgsqlDbType.Text, name),
            ("ownerToken", NpgsqlDbType.Uuid, ownerToken));

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new LockAcquireResult(false, 0, DateTimeOffset.MinValue);
        }

        long fencingToken = reader.GetInt64(0);
        DateTimeOffset expiresAt = (await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken)).ToUniversalTime();
        return new LockAcquireResult(true, fencingToken, expiresAt);
    }

    public async Task<LockAcquireResult> RenewAsync(
        string name,
        Guid ownerToken,
        long fencingToken,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernLockValidation.ValidateName(name);
        KernLockValidation.ValidateTtl(ttl);

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = CreateTimedCommand(
            connection,
            _renewDbClockSql,
            _renewClientClockSql,
            ttl,
            includeExpiryParam: true,
            ("name", NpgsqlDbType.Text, name),
            ("ownerToken", NpgsqlDbType.Uuid, ownerToken),
            ("fencingToken", NpgsqlDbType.Bigint, fencingToken));

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new LockAcquireResult(false, 0, DateTimeOffset.MinValue);
        }

        long confirmedToken = reader.GetInt64(0);
        DateTimeOffset expiresAt = (await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken)).ToUniversalTime();
        return new LockAcquireResult(true, confirmedToken, expiresAt);
    }

    public async Task<bool> ReleaseAsync(
        string name,
        Guid ownerToken,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernLockValidation.ValidateName(name);

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = CreateTimedCommand(
            connection,
            _releaseDbClockSql,
            _releaseClientClockSql,
            ttl: null,
            includeExpiryParam: false,
            ("name", NpgsqlDbType.Text, name),
            ("ownerToken", NpgsqlDbType.Uuid, ownerToken),
            ("fencingToken", NpgsqlDbType.Bigint, fencingToken));

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> ForceReleaseAsync(string name, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernLockValidation.ValidateName(name);

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = CreateTimedCommand(
            connection,
            _forceReleaseDbClockSql,
            _forceReleaseClientClockSql,
            ttl: null,
            includeExpiryParam: false,
            ("name", NpgsqlDbType.Text, name));

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<LockSummary>> ListActiveAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        KernLockValidation.ValidateLimit(limit);

        await EnsureInitializedAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = CreateTimedCommand(
            connection,
            _listActiveDbClockSql,
            _listActiveClientClockSql,
            ttl: null,
            includeExpiryParam: false,
            ("limit", NpgsqlDbType.Integer, limit));

        List<LockSummary> results = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string name = reader.GetString(0);
            Guid ownerToken = reader.GetGuid(1);
            long fencingToken = reader.GetInt64(2);
            DateTimeOffset acquiredAt = (await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken)).ToUniversalTime();
            DateTimeOffset expiresAt = (await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken)).ToUniversalTime();

            results.Add(new LockSummary(
                KernLockValidation.ComputeNameHash(name),
                ownerToken,
                fencingToken,
                acquiredAt,
                expiresAt));
        }

        return results;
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

        await PostgresLockSchema.EnsureAsync(_dataSource, cancellationToken);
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

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
#pragma warning restore CA2100
