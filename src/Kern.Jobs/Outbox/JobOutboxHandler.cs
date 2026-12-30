using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Data.Outbox;

namespace Kern.Jobs.Outbox;

public sealed record JobOutboxPayload(
    string Queue,
    string JobType,
    string PayloadJson,
    int MaxAttempts,
    TimeSpan Delay,
    string? DeduplicationKey);

public sealed class JobOutboxHandler : IOutboxHandler
{
    public const string OutboxKind = "job";

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly IQueueDriver _driver;

    public JobOutboxHandler(IQueueDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        _driver = driver;
    }

    public string Kind => OutboxKind;

    public async Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        JobOutboxPayload payload = JsonSerializer.Deserialize<JobOutboxPayload>(message.PayloadJson, SerializerOptions)
            ?? throw new JsonException("Job outbox payload deserialized to null.");

        if (!KernJobsValidator.IsValidQueueName(payload.Queue))
        {
            throw new InvalidOperationException("Job outbox payload contains an invalid queue name.");
        }

        if (string.IsNullOrWhiteSpace(payload.JobType) || string.IsNullOrWhiteSpace(payload.PayloadJson))
        {
            throw new InvalidOperationException("Job outbox payload is missing jobType or payloadJson.");
        }

        string effectiveDedupKey = string.IsNullOrWhiteSpace(payload.DeduplicationKey)
            ? $"outbox:{message.Id}"
            : payload.DeduplicationKey;

        await _driver.EnsureSchemaAsync(cancellationToken);
        _ = await _driver.PushAsync(
            new QueueEnqueueItem(
                payload.Queue,
                payload.JobType,
                payload.PayloadJson,
                Math.Max(1, payload.MaxAttempts),
                payload.Delay < TimeSpan.Zero ? TimeSpan.Zero : payload.Delay,
                effectiveDedupKey),
            cancellationToken);
    }
}
