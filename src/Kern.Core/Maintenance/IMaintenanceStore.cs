namespace Kern.Core.Maintenance;

/// <summary>
/// Multi-node persistence driver for cluster-wide maintenance mode state.
/// Implementations include PostgreSQL (<c>PostgresMaintenanceStore</c>), Redis (<c>RedisMaintenanceStore</c>),
/// and <see cref="InMemoryMaintenanceStore"/> for local dev/tests.
/// </summary>
public interface IMaintenanceStore
{
    /// <summary>
    /// Short identifier of the active store driver (for example, <c>"postgres"</c>, <c>"redis"</c>, or <c>"memory"</c>).
    /// </summary>
    string DriverName { get; }

    /// <summary>
    /// Ensures any underlying schema or storage structures exist. Safe to call concurrently across nodes.
    /// </summary>
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the current maintenance state. Returns a disabled state if maintenance has never been enabled.
    /// </summary>
    Task<MaintenanceState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enables maintenance mode atomically across the cluster.
    /// Accepts only a pre-hashed SHA-256 <paramref name="bypassSecretHash"/> (never plaintext — Rule 14).
    /// </summary>
    Task<MaintenanceState> EnableAsync(
        int retryAfterSeconds,
        string? message,
        string? bypassSecretHash,
        bool pauseQueueWorkers,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Disables maintenance mode atomically across the cluster and clears any stored bypass secret hash.
    /// </summary>
    Task<MaintenanceState> DisableAsync(CancellationToken cancellationToken = default);
}
