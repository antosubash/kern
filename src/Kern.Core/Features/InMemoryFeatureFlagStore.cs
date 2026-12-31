namespace Kern.Core.Features;

/// <summary>
/// Thread-safe in-memory <see cref="IFeatureFlagStore"/> fake for tests and zero-config local development.
/// Holds no static or global mutable state (Rule 9).
/// </summary>
public sealed class InMemoryFeatureFlagStore : IFeatureFlagStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, FeatureFlagDefinition> _flags = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public InMemoryFeatureFlagStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string DriverName => "in-memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FeatureFlagDefinition>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            FeatureFlagDefinition[] snapshot =
            [
                .. _flags.Values
                    .OrderBy(static flag => flag.Name, StringComparer.Ordinal)
                    .Select(static flag => flag.Normalize()),
            ];

            return Task.FromResult<IReadOnlyList<FeatureFlagDefinition>>(snapshot);
        }
    }

    public Task<FeatureFlagDefinition?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernFeatureFlagValidation.ValidateName(name);

        lock (_gate)
        {
            return Task.FromResult(_flags.TryGetValue(name, out FeatureFlagDefinition? flag)
                ? flag.Normalize()
                : null);
        }
    }

    public Task SetAsync(FeatureFlagDefinition definition, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(definition);
        KernFeatureFlagValidation.ValidateDefinition(definition);

        FeatureFlagDefinition stored = definition.Normalize() with
        {
            UpdatedAt = _timeProvider.GetUtcNow(),
        };

        lock (_gate)
        {
            _flags[stored.Name] = stored;
        }

        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernFeatureFlagValidation.ValidateName(name);

        lock (_gate)
        {
            return Task.FromResult(_flags.Remove(name));
        }
    }
}
