namespace Kern.Data.Outbox;

/// <summary>
/// Persisted transactional outbox message passed to an <see cref="IOutboxHandler"/> during relay.
/// </summary>
public sealed record OutboxMessage(
    long Id,
    string Kind,
    string PayloadJson,
    string? DedupKey,
    int Attempts,
    int MaxAttempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset AvailableAt,
    DateTimeOffset? DispatchedAt,
    DateTimeOffset? FailedAt,
    string? LastErrorType);

/// <summary>
/// Fenced lease claim returned by <see cref="IOutboxStore.ClaimBatchAsync"/>.
/// Mutations must supply both <see cref="Id"/> and <see cref="LeaseToken"/>.
/// </summary>
public sealed record OutboxClaimedMessage(
    long Id,
    string Kind,
    string PayloadJson,
    string? DedupKey,
    int Attempts,
    int MaxAttempts,
    Guid LeaseToken,
    DateTimeOffset ReservedUntil,
    DateTimeOffset CreatedAt)
{
    public OutboxMessage ToMessage() =>
        new(
            Id,
            Kind,
            PayloadJson,
            DedupKey,
            Attempts,
            MaxAttempts,
            CreatedAt,
            AvailableAt: CreatedAt,
            DispatchedAt: null,
            FailedAt: null,
            LastErrorType: null);
}

/// <summary>
/// Validated request to insert a row into the transactional outbox.
/// </summary>
public sealed record OutboxEnqueueRequest(
    string Kind,
    string PayloadJson,
    string? DedupKey = null,
    int MaxAttempts = 5,
    TimeSpan? Delay = null);

/// <summary>
/// Outcome of an outbox insert; <see cref="Enqueued"/> is <see langword="false"/> when deduplicated.
/// </summary>
public sealed record OutboxEnqueueResult(bool Enqueued, long? Id);

/// <summary>
/// Aggregate counts for operational visibility without exposing payloads or deduplication keys.
/// </summary>
public sealed record OutboxStats(
    long Pending,
    long Delayed,
    long Reserved,
    long Dispatched,
    long DeadLettered);

/// <summary>
/// Relay batch tuning parameters derived from <see cref="KernOutboxOptions"/>.
/// </summary>
public sealed record OutboxRelayOptions(
    int BatchSize,
    TimeSpan LeaseDuration,
    TimeSpan BaseRetryDelay,
    TimeSpan MaxRetryDelay,
    int MaxAttempts);

/// <summary>
/// Counts produced by a single relay batch execution.
/// </summary>
public sealed record OutboxRelayResult(
    int Claimed,
    int Dispatched,
    int Retried,
    int DeadLettered);
