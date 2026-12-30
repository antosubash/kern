using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Jobs.Batches;

internal static class PostgresJobBatchReader
{
    public static async Task<JobBatchRecord?> SelectBatchForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(PostgresJobBatchSql.SelectBatchForUpdate, connection, transaction);
        command.Parameters.Add("id", NpgsqlDbType.Uuid).Value = batchId;
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? await ReadBatchAsync(reader, cancellationToken) : null;
    }

    public static async Task<JobBatchItemRecord?> SelectItemForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid batchId,
        int sequence,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(PostgresJobBatchSql.SelectItemForUpdate, connection, transaction);
        command.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = batchId;
        command.Parameters.Add("sequence", NpgsqlDbType.Integer).Value = sequence;
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? await ReadItemAsync(reader, cancellationToken) : null;
    }

    public static async Task<JobBatchItemRecord?> SelectNextPendingItemAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid batchId,
        int afterSequence,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(PostgresJobBatchSql.SelectNextPendingItem, connection, transaction);
        command.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = batchId;
        command.Parameters.Add("sequence", NpgsqlDbType.Integer).Value = afterSequence;
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? await ReadItemAsync(reader, cancellationToken) : null;
    }

    public static async Task<int> SkipPendingItemsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(PostgresJobBatchSql.SkipPendingItems, connection, transaction);
        command.Parameters.Add("batchId", NpgsqlDbType.Uuid).Value = batchId;
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<JobBatchRecord> ReadBatchAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        string? thenJson = await reader.IsDBNullAsync(9, cancellationToken) ? null : reader.GetString(9);
        string? catchJson = await reader.IsDBNullAsync(10, cancellationToken) ? null : reader.GetString(10);
        string? finallyJson = await reader.IsDBNullAsync(11, cancellationToken) ? null : reader.GetString(11);
        DateTimeOffset? finishedAt = await reader.IsDBNullAsync(17, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(17, cancellationToken);
        DateTimeOffset? cancelledAt = await reader.IsDBNullAsync(18, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(18, cancellationToken);

        return new JobBatchRecord(
            reader.GetGuid(0),
            reader.GetString(1),
            JobBatchMappings.ParseMode(reader.GetString(2)),
            JobBatchMappings.ParseStatus(reader.GetString(3)),
            reader.GetBoolean(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt32(8),
            DeserializeCallback(thenJson),
            DeserializeCallback(catchJson),
            DeserializeCallback(finallyJson),
            reader.GetBoolean(12),
            reader.GetBoolean(13),
            reader.GetBoolean(14),
            await reader.GetFieldValueAsync<DateTimeOffset>(15, cancellationToken),
            await reader.GetFieldValueAsync<DateTimeOffset>(16, cancellationToken),
            finishedAt,
            cancelledAt);
    }

    public static async Task<JobBatchItemRecord> ReadItemAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        long? queueJobId = await reader.IsDBNullAsync(7, cancellationToken) ? null : reader.GetInt64(7);
        string? failureType = await reader.IsDBNullAsync(8, cancellationToken) ? null : reader.GetString(8);
        string? failureMessage = await reader.IsDBNullAsync(9, cancellationToken) ? null : reader.GetString(9);
        DateTimeOffset? completedAt = await reader.IsDBNullAsync(10, cancellationToken)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(10, cancellationToken);

        return new JobBatchItemRecord(
            reader.GetGuid(0),
            reader.GetInt32(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5),
            JobBatchMappings.ParseItemStatus(reader.GetString(6)),
            queueJobId,
            failureType,
            failureMessage,
            completedAt);
    }

    public static string? SerializeCallback(JobBatchCallbackSpec? callback) =>
        callback is null ? null : JsonSerializer.Serialize(callback, KernJobRegistry.SerializerOptions);

    private static JobBatchCallbackSpec? DeserializeCallback(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<JobBatchCallbackSpec>(json, KernJobRegistry.SerializerOptions);
}
