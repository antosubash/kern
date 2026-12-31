namespace Kern.Data.Outbox;

/// <summary>
/// Configuration for <see cref="KernOutboxPackage"/> and the multi-node transactional outbox relay.
/// </summary>
public sealed class KernOutboxOptions
{
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Uses the injected <see cref="TimeProvider"/> instead of PostgreSQL <c>now()</c>.
    /// Intended for deterministic tests only; leave <see langword="false"/> in multi-node production clusters.
    /// </summary>
    public bool UseClientClock { get; set; }

    public bool EnableBackgroundRelay { get; set; } = true;

    public int BatchSize { get; set; } = 50;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    public int MaxAttempts { get; set; } = 5;

    public TimeSpan BaseRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan? PruneDispatchedAfter { get; set; } = TimeSpan.FromDays(7);

    public TimeSpan PruneInterval { get; set; } = TimeSpan.FromHours(1);

    public int MaxKindLength { get; set; } = 128;

    public int MaxDedupKeyLength { get; set; } = 256;

    public int MaxPayloadBytes { get; set; } = 1024 * 1024;

    public OutboxRelayOptions ToRelayOptions() =>
        new(BatchSize, LeaseDuration, BaseRetryDelay, MaxRetryDelay, MaxAttempts);
}
