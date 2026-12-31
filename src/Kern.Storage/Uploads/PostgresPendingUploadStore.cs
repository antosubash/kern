using System.Collections.ObjectModel;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Storage.Uploads;

#pragma warning disable CA2100 // All SQL queries are compile-time const literals selected by flags; all values are strictly parameterized.
/// <summary>
/// Multi-node <see cref="IPendingUploadStore"/> backed by PostgreSQL with atomic status transitions,
/// <c>FOR UPDATE SKIP LOCKED</c> orphan claiming, and authoritative <c>now()</c> expiration.
/// </summary>
public sealed class PostgresPendingUploadStore : IPendingUploadStore, IAsyncDisposable, IDisposable
{
    private const string _insertSql = """
        INSERT INTO kern_pending_uploads (
            upload_id,
            object_key,
            safe_file_name,
            declared_content_type,
            declared_size,
            owner_id,
            status,
            custom_metadata_json,
            created_at,
            expires_at,
            confirmed_at
        )
        VALUES (
            @uploadId,
            @objectKey,
            @safeFileName,
            @declaredContentType,
            @declaredSize,
            @ownerId,
            @status,
            @customMetadataJson,
            @createdAt,
            @expiresAt,
            @confirmedAt
        );
        """;

    private const string _selectByIdSql = """
        SELECT
            upload_id,
            object_key,
            safe_file_name,
            declared_content_type,
            declared_size,
            owner_id,
            status,
            custom_metadata_json,
            created_at,
            expires_at,
            confirmed_at
        FROM kern_pending_uploads
        WHERE upload_id = @uploadId;
        """;

    private const string _confirmDbClockSql = """
        UPDATE kern_pending_uploads
        SET status = 1,
            confirmed_at = now()
        WHERE upload_id = @uploadId
          AND status = 0
          AND expires_at > now();
        """;

    private const string _confirmClientClockSql = """
        UPDATE kern_pending_uploads
        SET status = 1,
            confirmed_at = @now
        WHERE upload_id = @uploadId
          AND status = 0
          AND expires_at > @now;
        """;

    private const string _rejectSql = """
        UPDATE kern_pending_uploads
        SET status = 3
        WHERE upload_id = @uploadId
          AND status = 0;
        """;

    private const string _claimExpiredDbClockSql = """
        WITH due AS (
            SELECT upload_id
            FROM kern_pending_uploads
            WHERE status = 0
              AND expires_at <= now()
            ORDER BY expires_at, upload_id
            LIMIT @limit
            FOR UPDATE SKIP LOCKED
        )
        UPDATE kern_pending_uploads AS target
        SET status = 2
        FROM due
        WHERE target.upload_id = due.upload_id
        RETURNING
            target.upload_id,
            target.object_key,
            target.safe_file_name,
            target.declared_content_type,
            target.declared_size,
            target.owner_id,
            target.status,
            target.custom_metadata_json,
            target.created_at,
            target.expires_at,
            target.confirmed_at;
        """;

    private const string _claimExpiredClientClockSql = """
        WITH due AS (
            SELECT upload_id
            FROM kern_pending_uploads
            WHERE status = 0
              AND expires_at <= @now
            ORDER BY expires_at, upload_id
            LIMIT @limit
            FOR UPDATE SKIP LOCKED
        )
        UPDATE kern_pending_uploads AS target
        SET status = 2
        FROM due
        WHERE target.upload_id = due.upload_id
        RETURNING
            target.upload_id,
            target.object_key,
            target.safe_file_name,
            target.declared_content_type,
            target.declared_size,
            target.owner_id,
            target.status,
            target.custom_metadata_json,
            target.created_at,
            target.expires_at,
            target.confirmed_at;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useClientClock;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaEnsured;
    private bool _disposed;

    public PostgresPendingUploadStore(
        string connectionString,
        TimeProvider? timeProvider = null,
        bool useClientClock = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _ownsDataSource = true;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _useClientClock = useClientClock;
    }

    public PostgresPendingUploadStore(
        NpgsqlDataSource dataSource,
        TimeProvider? timeProvider = null,
        bool useClientClock = false)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        _dataSource = dataSource;
        _ownsDataSource = false;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _useClientClock = useClientClock;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Volatile.Read(ref _schemaEnsured))
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_schemaEnsured)
            {
                return;
            }

            await PostgresPendingUploadSchema.EnsureAsync(_dataSource, cancellationToken);
            Volatile.Write(ref _schemaEnsured, true);
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    public async Task CreateAsync(PendingUploadRecord record, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(record);

        await EnsureSchemaAsync(cancellationToken);

        string? metadataJson = record.CustomMetadata.Count > 0
            ? JsonSerializer.Serialize(new Dictionary<string, string>(record.CustomMetadata, StringComparer.OrdinalIgnoreCase))
            : null;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_insertSql, connection);

        command.Parameters.AddWithValue("uploadId", record.UploadId);
        command.Parameters.AddWithValue("objectKey", record.ObjectKey);
        command.Parameters.AddWithValue("safeFileName", record.SafeFileName);
        command.Parameters.AddWithValue("declaredContentType", record.DeclaredContentType);
        command.Parameters.AddWithValue("declaredSize", record.DeclaredSize);
        command.Parameters.Add(new NpgsqlParameter("ownerId", NpgsqlDbType.Text)
        {
            Value = record.OwnerId is null ? DBNull.Value : record.OwnerId,
        });
        command.Parameters.AddWithValue("status", (short)record.Status);
        command.Parameters.Add(new NpgsqlParameter("customMetadataJson", NpgsqlDbType.Jsonb)
        {
            Value = metadataJson is null ? DBNull.Value : metadataJson,
        });
        command.Parameters.AddWithValue("createdAt", record.CreatedAt.ToUniversalTime());
        command.Parameters.AddWithValue("expiresAt", record.ExpiresAt.ToUniversalTime());
        command.Parameters.Add(new NpgsqlParameter("confirmedAt", NpgsqlDbType.TimestampTz)
        {
            Value = record.ConfirmedAt.HasValue ? record.ConfirmedAt.Value.ToUniversalTime() : DBNull.Value,
        });

        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PendingUploadRecord?> GetAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_selectByIdSql, connection);
        command.Parameters.AddWithValue("uploadId", uploadId);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadRecord(reader);
    }

    public async Task<bool> TryConfirmAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        string sql = _useClientClock ? _confirmClientClockSql : _confirmDbClockSql;
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("uploadId", uploadId);
        if (_useClientClock)
        {
            command.Parameters.AddWithValue("now", _timeProvider.GetUtcNow().ToUniversalTime());
        }

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> TryRejectAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_rejectSql, connection);
        command.Parameters.AddWithValue("uploadId", uploadId);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<PendingUploadRecord>> ClaimExpiredAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        await EnsureSchemaAsync(cancellationToken);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        string sql = _useClientClock ? _claimExpiredClientClockSql : _claimExpiredDbClockSql;
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("limit", limit);
        if (_useClientClock)
        {
            command.Parameters.AddWithValue("now", _timeProvider.GetUtcNow().ToUniversalTime());
        }

        List<PendingUploadRecord> records = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(ReadRecord(reader));
        }

        return records;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _schemaLock.Dispose();
        if (_ownsDataSource)
        {
            _dataSource.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _schemaLock.Dispose();
        if (_ownsDataSource)
        {
            await _dataSource.DisposeAsync();
        }
    }

    private static PendingUploadRecord ReadRecord(NpgsqlDataReader reader)
    {
        string? metadataJson = reader.IsDBNull(7) ? null : reader.GetString(7);
        IReadOnlyDictionary<string, string> customMetadata = StorageObjectMetadata.EmptyMetadata;
        if (!string.IsNullOrWhiteSpace(metadataJson))
        {
            Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson);
            if (parsed is { Count: > 0 })
            {
                customMetadata = new ReadOnlyDictionary<string, string>(
                    new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase));
            }
        }

        return new PendingUploadRecord(
            UploadId: reader.GetGuid(0),
            ObjectKey: reader.GetString(1),
            SafeFileName: reader.GetString(2),
            DeclaredContentType: reader.GetString(3),
            DeclaredSize: reader.GetInt64(4),
            OwnerId: reader.IsDBNull(5) ? null : reader.GetString(5),
            Status: (PendingUploadStatus)reader.GetInt16(6),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(8),
            ExpiresAt: reader.GetFieldValue<DateTimeOffset>(9),
            ConfirmedAt: reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            CustomMetadata: customMetadata);
    }
}
