namespace Kern.Core.Features;

/// <summary>
/// Backing store contract for multi-node feature flag definitions.
/// </summary>
public interface IFeatureFlagStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FeatureFlagDefinition>> ListAsync(CancellationToken cancellationToken = default);

    Task<FeatureFlagDefinition?> GetAsync(string name, CancellationToken cancellationToken = default);

    Task SetAsync(FeatureFlagDefinition definition, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default);
}
