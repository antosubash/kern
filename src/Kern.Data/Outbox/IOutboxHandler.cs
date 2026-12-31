namespace Kern.Data.Outbox;

/// <summary>
/// Dispatches committed outbox messages for a specific <see cref="Kind"/> to a target subsystem.
/// Implementations must be idempotent because delivery is at-least-once across relay retries.
/// </summary>
public interface IOutboxHandler
{
    string Kind { get; }

    Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken);
}
