namespace Kern.Jobs.Ticks;

/// <summary>
/// A node-local repeating task executed inside every host process via <see cref="PeriodicTimer"/>.
/// For work that must run once across a multi-node fleet, dispatch a deduplicated job via <see cref="IKernQueue"/>.
/// </summary>
public sealed class KernTick
{
    public required string Name { get; init; }

    public required TimeSpan Every { get; init; }

    public bool RunOnShutdown { get; init; }

    public required Func<IServiceProvider, CancellationToken, Task> ExecuteAsync { get; init; }
}
