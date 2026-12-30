namespace Kern.Core;

/// <summary>
/// Extends a Kern application with services, middleware, routes, commands, assets, or subsystem registrations.
/// Install packages by adding them to <see cref="KernOptions.Packages"/>.
/// </summary>
public interface IKernPackage
{
    /// <summary>
    /// Registers the package's components on <paramref name="app"/>.
    /// Kern may call this method more than once on the same instance (for example, when listing commands
    /// before building the web host), so implementations must be idempotent and free of global state.
    /// </summary>
    void Register(KernPackageRegistrar app);
}
