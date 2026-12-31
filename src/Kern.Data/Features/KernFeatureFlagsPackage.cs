using Kern.Core;
using Kern.Core.Features;
using Kern.Core.Features.Commands;

namespace Kern.Data.Features;

/// <summary>
/// Installs multi-node feature flags powered by <c>Microsoft.FeatureManagement</c>,
/// <c>HybridCache</c>, and PostgreSQL (<see cref="PostgresFeatureFlagStore"/>) or
/// <see cref="InMemoryFeatureFlagStore"/> for local dev/tests, along with
/// <c>feature:list</c>, <c>feature:enable</c>, and <c>feature:disable</c> CLI commands.
/// </summary>
public sealed class KernFeatureFlagsPackage : IKernPackage
{
    private readonly Action<KernFeatureFlagsOptions>? _configure;

    public KernFeatureFlagsPackage(Action<KernFeatureFlagsOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernFeatureFlagsOptions options = new();
            _configure?.Invoke(options);
            KernFeatureFlagsValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernFeatureFlags(_configure));
        app.Commands(
            new FeatureListCommand(),
            new FeatureEnableCommand(),
            new FeatureDisableCommand());
    }
}
