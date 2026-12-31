using Kern.Core.Webhooks;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Webhooks;

#pragma warning disable CA2100 // All SQL statements are compile-time constants selected by clock mode; all values are parameterized.
/// <summary>
/// Multi-node <see cref="IWebhookStore"/> backed by PostgreSQL with Data Protection-encrypted
/// signing secrets, authoritative database clocks (<c>now()</c>), and transactional
/// failure counting/auto-disable semantics (Rules 9, 13 &amp; 14).
/// </summary>
public sealed partial class PostgresWebhookStore : IWebhookStore, IAsyncDisposable, IDisposable
{
    private const string _autoDisableReason = "auto_disabled_max_failures";

    private const string _insertEndpointDbClockSql = """
        INSERT INTO kern_webhook_endpoints (
            id, url, secret_protected, event_types, enabled,
            consecutive_failures, disabled_at, disabled_reason, created_at, updated_at
        )
        VALUES (
            @id, @url, @secretProtected, @eventTypes, @enabled,
            0, CASE WHEN @enabled THEN NULL ELSE now() END, @disabledReason, now(), now()
        )
        RETURNING id, url, event_types, enabled, consecutive_failures, disabled_at, disabled_reason, created_at, updated_at;
        """;

    private const string _insertEndpointClientClockSql = """
        INSERT INTO kern_webhook_endpoints (
            id, url, secret_protected, event_types, enabled,
            consecutive_failures, disabled_at, disabled_reason, created_at, updated_at
        )
        VALUES (
            @id, @url, @secretProtected, @eventTypes, @enabled,
            0, @disabledAt, @disabledReason, @now, @now
        )
        RETURNING id, url, event_types, enabled, consecutive_failures, disabled_at, disabled_reason, created_at, updated_at;
        """;

    private const string _selectEndpointSql = """
        SELECT id, url, event_types, enabled, consecutive_failures, disabled_at, disabled_reason, created_at, updated_at
        FROM kern_webhook_endpoints
        WHERE id = @id;
        """;

    private const string _selectEndpointWithSecretSql = """
        SELECT id, url, event_types, enabled, consecutive_failures, disabled_at, disabled_reason, created_at, updated_at, secret_protected
        FROM kern_webhook_endpoints
        WHERE id = @id;
        """;

    private const string _listAllEndpointsSql = """
        SELECT id, url, event_types, enabled, consecutive_failures, disabled_at, disabled_reason, created_at, updated_at
        FROM kern_webhook_endpoints
        ORDER BY created_at DESC, id DESC
        LIMIT @limit;
        """;

    private const string _listEnabledEndpointsSql = """
        SELECT id, url, event_types, enabled, consecutive_failures, disabled_at, disabled_reason, created_at, updated_at
        FROM kern_webhook_endpoints
        WHERE enabled = true
        ORDER BY created_at DESC, id DESC
        LIMIT @limit;
        """;

    private const string _listSubscribedEndpointsSql = """
        SELECT id, url, event_types, enabled, consecutive_failures, disabled_at, disabled_reason, created_at, updated_at
        FROM kern_webhook_endpoints
        WHERE enabled = true
          AND (event_types @> ARRAY[@eventType]::text[] OR event_types @> ARRAY['*']::text[])
        ORDER BY created_at ASC, id ASC;
        """;

    private const string _setEndpointEnabledDbClockSql = """
        UPDATE kern_webhook_endpoints
        SET enabled = @enabled,
            consecutive_failures = CASE WHEN @enabled THEN 0 ELSE consecutive_failures END,
            disabled_at = CASE WHEN @enabled THEN NULL ELSE COALESCE(disabled_at, now()) END,
            disabled_reason = CASE WHEN @enabled THEN NULL ELSE @reason END,
            updated_at = now()
        WHERE id = @id;
        """;

    private const string _setEndpointEnabledClientClockSql = """
        UPDATE kern_webhook_endpoints
        SET enabled = @enabled,
            consecutive_failures = CASE WHEN @enabled THEN 0 ELSE consecutive_failures END,
            disabled_at = CASE WHEN @enabled THEN NULL ELSE COALESCE(disabled_at, @now) END,
            disabled_reason = CASE WHEN @enabled THEN NULL ELSE @reason END,
            updated_at = @now
        WHERE id = @id;
        """;

    private const string _deleteEndpointSql = """
        DELETE FROM kern_webhook_endpoints
        WHERE id = @id;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly IDataProtector _secretProtector;
    private readonly bool _useClientClock;
    private readonly bool _allowInsecureHttp;

    public PostgresWebhookStore(
        string connectionString,
        TimeProvider timeProvider,
        IDataProtectionProvider dataProtectionProvider,
        bool useClientClock = false,
        bool allowInsecureHttp = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);

        _dataSource = NpgsqlDataSource.Create(connectionString);
        _timeProvider = timeProvider;
        _secretProtector = dataProtectionProvider.CreateProtector(WebhookDefaults.DataProtectionPurpose);
        _useClientClock = useClientClock;
        _allowInsecureHttp = allowInsecureHttp;
    }

    public string DriverName => "postgres";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) =>
        PostgresWebhookSchema.EnsureAsync(_dataSource, cancellationToken);

    public async Task<WebhookEndpointRecord> CreateEndpointAsync(
        WebhookEndpointRegistration registration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);

        if (!WebhookValidation.TryValidateEndpointUrl(registration.Url, _allowInsecureHttp, out _, out string? urlError))
        {
            throw new ArgumentException(urlError, nameof(registration));
        }

        if (!WebhookValidation.TryValidateSecret(registration.Secret, out string? secretError))
        {
            throw new ArgumentException(secretError, nameof(registration));
        }

        if (!WebhookValidation.TryValidateEventTypes(registration.EventTypes, out IReadOnlyList<string> eventTypes, out string? eventError))
        {
            throw new ArgumentException(eventError, nameof(registration));
        }

        Guid id = registration.Id is { } explicitId && explicitId != Guid.Empty
            ? explicitId
            : Guid.CreateVersion7();
        string protectedSecret = _secretProtector.Protect(registration.Secret);
        string? disabledReason = registration.Enabled ? null : "disabled_on_create";

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        string sql = _useClientClock ? _insertEndpointClientClockSql : _insertEndpointDbClockSql;
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("url", registration.Url);
        command.Parameters.AddWithValue("secretProtected", protectedSecret);
        command.Parameters.Add(new NpgsqlParameter("eventTypes", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = eventTypes.ToArray(),
        });
        command.Parameters.AddWithValue("enabled", registration.Enabled);
        command.Parameters.Add(new NpgsqlParameter("disabledReason", NpgsqlDbType.Text)
        {
            Value = (object?)disabledReason ?? DBNull.Value,
        });

        if (_useClientClock)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            command.Parameters.AddWithValue("now", now);
            command.Parameters.Add(new NpgsqlParameter("disabledAt", NpgsqlDbType.TimestampTz)
            {
                Value = registration.Enabled ? DBNull.Value : now,
            });
        }

        try
        {
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Failed to insert webhook endpoint.");
            }

            return ReadEndpoint(reader);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException($"Webhook endpoint '{id:D}' already exists.", ex);
        }
    }

    public async Task<WebhookEndpointRecord?> GetEndpointAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        if (endpointId == Guid.Empty)
        {
            return null;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_selectEndpointSql, connection);
        command.Parameters.AddWithValue("id", endpointId);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadEndpoint(reader) : null;
    }

    public async Task<WebhookEndpointWithSecret?> GetEndpointWithSecretAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        if (endpointId == Guid.Empty)
        {
            return null;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_selectEndpointWithSecretSql, connection);
        command.Parameters.AddWithValue("id", endpointId);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        WebhookEndpointRecord record = ReadEndpoint(reader);
        string protectedSecret = reader.GetString(9);
        string secret = _secretProtector.Unprotect(protectedSecret);
        return new WebhookEndpointWithSecret(record, secret);
    }

    public async Task<IReadOnlyList<WebhookEndpointRecord>> ListEndpointsAsync(
        bool includeDisabled = true,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        }

        int cappedLimit = Math.Min(limit, 500);
        string sql = includeDisabled ? _listAllEndpointsSql : _listEnabledEndpointsSql;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("limit", cappedLimit);

        List<WebhookEndpointRecord> results = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadEndpoint(reader));
        }

        return results;
    }

    public async Task<IReadOnlyList<WebhookEndpointRecord>> ListSubscribedEndpointsAsync(
        string eventType,
        CancellationToken cancellationToken = default)
    {
        if (!WebhookValidation.TryValidateEventType(eventType, allowWildcard: false, out string? error))
        {
            throw new ArgumentException(error, nameof(eventType));
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_listSubscribedEndpointsSql, connection);
        command.Parameters.AddWithValue("eventType", eventType);

        List<WebhookEndpointRecord> results = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadEndpoint(reader));
        }

        return results;
    }

    public async Task<bool> SetEndpointEnabledAsync(
        Guid endpointId,
        bool enabled,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (endpointId == Guid.Empty)
        {
            return false;
        }

        string? sanitizedReason = enabled ? null : WebhookValidation.SanitizeErrorType(reason) ?? "disabled_manually";
        string sql = _useClientClock ? _setEndpointEnabledClientClockSql : _setEndpointEnabledDbClockSql;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("id", endpointId);
        command.Parameters.AddWithValue("enabled", enabled);
        command.Parameters.Add(new NpgsqlParameter("reason", NpgsqlDbType.Text)
        {
            Value = (object?)sanitizedReason ?? DBNull.Value,
        });
        if (_useClientClock)
        {
            command.Parameters.AddWithValue("now", _timeProvider.GetUtcNow());
        }

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> DeleteEndpointAsync(
        Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        if (endpointId == Guid.Empty)
        {
            return false;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_deleteEndpointSql, connection);
        command.Parameters.AddWithValue("id", endpointId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    public void Dispose() => _dataSource.Dispose();

    private static WebhookEndpointRecord ReadEndpoint(NpgsqlDataReader reader) =>
        new(
            Id: reader.GetGuid(0),
            Url: reader.GetString(1),
            EventTypes: reader.GetFieldValue<string[]>(2),
            Enabled: reader.GetBoolean(3),
            ConsecutiveFailures: reader.GetInt32(4),
            DisabledAt: reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
            DisabledReason: reader.IsDBNull(6) ? null : reader.GetString(6),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(7),
            UpdatedAt: reader.GetFieldValue<DateTimeOffset>(8));
}
