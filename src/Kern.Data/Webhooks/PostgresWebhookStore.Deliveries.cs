using Kern.Core.Webhooks;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Data.Webhooks;

#pragma warning disable CA2100 // All SQL statements are compile-time constants selected by clock mode; all values are parameterized.
public sealed partial class PostgresWebhookStore
{
    private const string _insertDeliveryDbClockSql = """
        INSERT INTO kern_webhook_deliveries (
            id, endpoint_id, event_type, status, attempts, max_attempts,
            next_attempt_at, created_at, updated_at
        )
        VALUES (
            @id, @endpointId, @eventType, 0, 0, @maxAttempts,
            now(), now(), now()
        )
        RETURNING id, endpoint_id, event_type, status, attempts, max_attempts,
                  last_status_code, last_latency_ms, last_error_type,
                  next_attempt_at, delivered_at, created_at, updated_at;
        """;

    private const string _insertDeliveryClientClockSql = """
        INSERT INTO kern_webhook_deliveries (
            id, endpoint_id, event_type, status, attempts, max_attempts,
            next_attempt_at, created_at, updated_at
        )
        VALUES (
            @id, @endpointId, @eventType, 0, 0, @maxAttempts,
            @now, @now, @now
        )
        RETURNING id, endpoint_id, event_type, status, attempts, max_attempts,
                  last_status_code, last_latency_ms, last_error_type,
                  next_attempt_at, delivered_at, created_at, updated_at;
        """;

    private const string _selectDeliverySql = """
        SELECT id, endpoint_id, event_type, status, attempts, max_attempts,
               last_status_code, last_latency_ms, last_error_type,
               next_attempt_at, delivered_at, created_at, updated_at
        FROM kern_webhook_deliveries
        WHERE id = @id;
        """;

    private const string _listAllDeliveriesSql = """
        SELECT id, endpoint_id, event_type, status, attempts, max_attempts,
               last_status_code, last_latency_ms, last_error_type,
               next_attempt_at, delivered_at, created_at, updated_at
        FROM kern_webhook_deliveries
        ORDER BY created_at DESC, id DESC
        LIMIT @limit;
        """;

    private const string _listEndpointDeliveriesSql = """
        SELECT id, endpoint_id, event_type, status, attempts, max_attempts,
               last_status_code, last_latency_ms, last_error_type,
               next_attempt_at, delivered_at, created_at, updated_at
        FROM kern_webhook_deliveries
        WHERE endpoint_id = @endpointId
        ORDER BY created_at DESC, id DESC
        LIMIT @limit;
        """;

    private const string _lockDeliveryEndpointSql = """
        SELECT d.endpoint_id, e.enabled, e.consecutive_failures
        FROM kern_webhook_deliveries d
        INNER JOIN kern_webhook_endpoints e ON e.id = d.endpoint_id
        WHERE d.id = @deliveryId
        FOR UPDATE OF e, d;
        """;

    private const string _updateEndpointSuccessDbClockSql = """
        UPDATE kern_webhook_endpoints
        SET consecutive_failures = 0,
            updated_at = now()
        WHERE id = @endpointId;
        """;

    private const string _updateEndpointSuccessClientClockSql = """
        UPDATE kern_webhook_endpoints
        SET consecutive_failures = 0,
            updated_at = @now
        WHERE id = @endpointId;
        """;

    private const string _updateEndpointFailureDbClockSql = """
        UPDATE kern_webhook_endpoints
        SET consecutive_failures = @consecutiveFailures,
            enabled = @enabled,
            disabled_at = CASE WHEN @disableNow THEN COALESCE(disabled_at, now()) ELSE disabled_at END,
            disabled_reason = CASE WHEN @disableNow THEN @disabledReason ELSE disabled_reason END,
            updated_at = now()
        WHERE id = @endpointId;
        """;

    private const string _updateEndpointFailureClientClockSql = """
        UPDATE kern_webhook_endpoints
        SET consecutive_failures = @consecutiveFailures,
            enabled = @enabled,
            disabled_at = CASE WHEN @disableNow THEN COALESCE(disabled_at, @now) ELSE disabled_at END,
            disabled_reason = CASE WHEN @disableNow THEN @disabledReason ELSE disabled_reason END,
            updated_at = @now
        WHERE id = @endpointId;
        """;

    private const string _updateDeliveryAttemptDbClockSql = """
        UPDATE kern_webhook_deliveries
        SET status = @status,
            attempts = attempts + 1,
            last_status_code = @statusCode,
            last_latency_ms = @latencyMs,
            last_error_type = @errorType,
            next_attempt_at = @nextAttemptAt,
            delivered_at = CASE WHEN @succeeded THEN now() ELSE delivered_at END,
            updated_at = now()
        WHERE id = @deliveryId
        RETURNING id, endpoint_id, event_type, status, attempts, max_attempts,
                  last_status_code, last_latency_ms, last_error_type,
                  next_attempt_at, delivered_at, created_at, updated_at;
        """;

    private const string _updateDeliveryAttemptClientClockSql = """
        UPDATE kern_webhook_deliveries
        SET status = @status,
            attempts = attempts + 1,
            last_status_code = @statusCode,
            last_latency_ms = @latencyMs,
            last_error_type = @errorType,
            next_attempt_at = @nextAttemptAt,
            delivered_at = CASE WHEN @succeeded THEN @now ELSE delivered_at END,
            updated_at = @now
        WHERE id = @deliveryId
        RETURNING id, endpoint_id, event_type, status, attempts, max_attempts,
                  last_status_code, last_latency_ms, last_error_type,
                  next_attempt_at, delivered_at, created_at, updated_at;
        """;

    public async Task<WebhookDeliveryRecord> CreateDeliveryAsync(
        WebhookDeliveryWorkItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.DeliveryId == Guid.Empty)
        {
            throw new ArgumentException("DeliveryId must not be empty.", nameof(item));
        }

        if (item.EndpointId == Guid.Empty)
        {
            throw new ArgumentException("EndpointId must not be empty.", nameof(item));
        }

        if (!WebhookValidation.TryValidateEventType(item.EventType, allowWildcard: false, out string? eventError))
        {
            throw new ArgumentException(eventError, nameof(item));
        }

        if (item.MaxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(item), "MaxAttempts must be at least 1.");
        }

        string sql = _useClientClock ? _insertDeliveryClientClockSql : _insertDeliveryDbClockSql;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("id", item.DeliveryId);
        command.Parameters.AddWithValue("endpointId", item.EndpointId);
        command.Parameters.AddWithValue("eventType", item.EventType);
        command.Parameters.AddWithValue("maxAttempts", item.MaxAttempts);
        if (_useClientClock)
        {
            command.Parameters.AddWithValue("now", _timeProvider.GetUtcNow());
        }

        try
        {
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Failed to insert webhook delivery.");
            }

            return ReadDelivery(reader);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new InvalidOperationException($"Webhook endpoint '{item.EndpointId:D}' does not exist.", ex);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException($"Webhook delivery '{item.DeliveryId:D}' already exists.", ex);
        }
    }

    public async Task<WebhookDeliveryRecord?> GetDeliveryAsync(
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        if (deliveryId == Guid.Empty)
        {
            return null;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(_selectDeliverySql, connection);
        command.Parameters.AddWithValue("id", deliveryId);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadDelivery(reader) : null;
    }

    public async Task<IReadOnlyList<WebhookDeliveryRecord>> ListDeliveriesAsync(
        Guid? endpointId = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        }

        int cappedLimit = Math.Min(limit, 500);
        string sql = endpointId.HasValue ? _listEndpointDeliveriesSql : _listAllDeliveriesSql;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        if (endpointId.HasValue)
        {
            command.Parameters.AddWithValue("endpointId", endpointId.Value);
        }

        command.Parameters.AddWithValue("limit", cappedLimit);

        List<WebhookDeliveryRecord> results = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadDelivery(reader));
        }

        return results;
    }

    public async Task<WebhookDeliveryRecord?> RecordAttemptAsync(
        Guid deliveryId,
        WebhookDeliveryAttemptResult attempt,
        DateTimeOffset? nextAttemptAt,
        bool markTerminalFailure,
        int autoDisableThreshold,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);

        if (autoDisableThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(autoDisableThreshold), "AutoDisableThreshold must be at least 1.");
        }

        string? sanitizedError = attempt.Succeeded ? null : WebhookValidation.SanitizeErrorType(attempt.ErrorType);
        double latencyMs = attempt.LatencyMs < 0 || double.IsNaN(attempt.LatencyMs) || double.IsInfinity(attempt.LatencyMs)
            ? 0
            : attempt.LatencyMs;
        DateTimeOffset? clientNow = _useClientClock ? _timeProvider.GetUtcNow() : null;

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        Guid endpointId;
        bool endpointEnabled;
        int currentFailures;

        await using (NpgsqlCommand lockCmd = new(_lockDeliveryEndpointSql, connection, transaction))
        {
            lockCmd.Parameters.AddWithValue("deliveryId", deliveryId);
            await using NpgsqlDataReader lockReader = await lockCmd.ExecuteReaderAsync(cancellationToken);
            if (!await lockReader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            endpointId = lockReader.GetGuid(0);
            endpointEnabled = lockReader.GetBoolean(1);
            currentFailures = lockReader.GetInt32(2);
        }

        WebhookDeliveryStatus newStatus;
        DateTimeOffset? updatedNextAttemptAt;

        if (attempt.Succeeded)
        {
            newStatus = WebhookDeliveryStatus.Delivered;
            updatedNextAttemptAt = null;

            string endpointSql = _useClientClock ? _updateEndpointSuccessClientClockSql : _updateEndpointSuccessDbClockSql;
            await using NpgsqlCommand endpointCmd = new(endpointSql, connection, transaction);
            endpointCmd.Parameters.AddWithValue("endpointId", endpointId);
            if (_useClientClock)
            {
                endpointCmd.Parameters.AddWithValue("now", clientNow!.Value);
            }

            _ = await endpointCmd.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            int newFailures = currentFailures + 1;
            bool shouldDisable = attempt.DisableEndpointImmediately || newFailures >= autoDisableThreshold;
            bool disableNow = shouldDisable && endpointEnabled;
            bool endpointDisabled = !endpointEnabled || shouldDisable;
            string? disabledReason = attempt.DisableEndpointImmediately
                ? (sanitizedError ?? "auto_disabled")
                : _autoDisableReason;

            string endpointSql = _useClientClock ? _updateEndpointFailureClientClockSql : _updateEndpointFailureDbClockSql;
            await using NpgsqlCommand endpointCmd = new(endpointSql, connection, transaction);
            endpointCmd.Parameters.AddWithValue("endpointId", endpointId);
            endpointCmd.Parameters.AddWithValue("consecutiveFailures", newFailures);
            endpointCmd.Parameters.AddWithValue("enabled", !endpointDisabled);
            endpointCmd.Parameters.AddWithValue("disableNow", disableNow);
            endpointCmd.Parameters.Add(new NpgsqlParameter("disabledReason", NpgsqlDbType.Text)
            {
                Value = (object?)disabledReason ?? DBNull.Value,
            });
            if (_useClientClock)
            {
                endpointCmd.Parameters.AddWithValue("now", clientNow!.Value);
            }

            _ = await endpointCmd.ExecuteNonQueryAsync(cancellationToken);

            if (endpointDisabled)
            {
                newStatus = WebhookDeliveryStatus.Disabled;
                updatedNextAttemptAt = null;
            }
            else if (markTerminalFailure)
            {
                newStatus = WebhookDeliveryStatus.Failed;
                updatedNextAttemptAt = null;
            }
            else
            {
                newStatus = WebhookDeliveryStatus.Retrying;
                updatedNextAttemptAt = nextAttemptAt;
            }
        }

        string deliverySql = _useClientClock ? _updateDeliveryAttemptClientClockSql : _updateDeliveryAttemptDbClockSql;
        WebhookDeliveryRecord updated;
        await using (NpgsqlCommand deliveryCmd = new(deliverySql, connection, transaction))
        {
            deliveryCmd.Parameters.AddWithValue("deliveryId", deliveryId);
            deliveryCmd.Parameters.AddWithValue("status", (short)newStatus);
            deliveryCmd.Parameters.Add(new NpgsqlParameter("statusCode", NpgsqlDbType.Integer)
            {
                Value = attempt.StatusCode.HasValue ? attempt.StatusCode.Value : DBNull.Value,
            });
            deliveryCmd.Parameters.AddWithValue("latencyMs", latencyMs);
            deliveryCmd.Parameters.Add(new NpgsqlParameter("errorType", NpgsqlDbType.Text)
            {
                Value = (object?)sanitizedError ?? DBNull.Value,
            });
            deliveryCmd.Parameters.Add(new NpgsqlParameter("nextAttemptAt", NpgsqlDbType.TimestampTz)
            {
                Value = updatedNextAttemptAt.HasValue ? updatedNextAttemptAt.Value : DBNull.Value,
            });
            deliveryCmd.Parameters.AddWithValue("succeeded", attempt.Succeeded);
            if (_useClientClock)
            {
                deliveryCmd.Parameters.AddWithValue("now", clientNow!.Value);
            }

            await using NpgsqlDataReader reader = await deliveryCmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            updated = ReadDelivery(reader);
        }

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    private static WebhookDeliveryRecord ReadDelivery(NpgsqlDataReader reader) =>
        new(
            Id: reader.GetGuid(0),
            EndpointId: reader.GetGuid(1),
            EventType: reader.GetString(2),
            Status: (WebhookDeliveryStatus)reader.GetInt16(3),
            Attempts: reader.GetInt32(4),
            MaxAttempts: reader.GetInt32(5),
            LastStatusCode: reader.IsDBNull(6) ? null : reader.GetInt32(6),
            LastLatencyMs: reader.IsDBNull(7) ? null : reader.GetDouble(7),
            LastErrorType: reader.IsDBNull(8) ? null : reader.GetString(8),
            NextAttemptAt: reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
            DeliveredAt: reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(11),
            UpdatedAt: reader.GetFieldValue<DateTimeOffset>(12));
}
