namespace Kern.Data.Locks;

/// <summary>
/// Configuration options for <see cref="KernLocksPackage"/> and <see cref="KernLocksExtensions.AddKernLocks"/>.
/// </summary>
public sealed class KernLocksOptions
{
    /// <summary>
    /// PostgreSQL connection string for <see cref="PostgresLockStore"/>. When <c>null</c>,
    /// registers <c>InMemoryLockStore</c> for tests and zero-config local development.
    /// </summary>
    public string? PostgresConnectionString { get; set; }
}
