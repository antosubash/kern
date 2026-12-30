using Kern.Core;
using Kern.Verify.Commands;

namespace Kern.Verify;

/// <summary>
/// Installs the Kern verification framework, built-in framework verifiers, endpoint auth matrix verifier,
/// and the <c>verify</c> console command as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernVerifyPackage : IKernPackage
{
    private readonly Action<KernVerifyOptions>? _configure;

    public KernVerifyPackage(Action<KernVerifyOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernVerifyOptions options = new();
            _configure?.Invoke(options);
            KernVerifyValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernVerify(_configure));
        app.Commands(new VerifyCommand());
    }
}
