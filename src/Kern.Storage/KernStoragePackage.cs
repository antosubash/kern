using Kern.Core;
using Kern.Storage.Commands;

namespace Kern.Storage;

/// <summary>
/// Installs multi-node object storage (<see cref="IKernStorage"/>), startup validation,
/// presigned upload coordination (<see cref="Kern.Storage.Uploads.IKernUploadCoordinator"/>),
/// health checks, and <c>storage:info</c> / <c>storage:check</c> CLI commands as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernStoragePackage : IKernPackage
{
    private readonly Action<KernStorageOptions>? _configure;

    public KernStoragePackage(Action<KernStorageOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernStorageOptions options = new();
            _configure?.Invoke(options);
            KernStorageValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernStorage(_configure));

        app.Commands(
            new StorageInfoCommand(),
            new StorageCheckCommand());
    }
}
