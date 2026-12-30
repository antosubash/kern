using Kern.Auth.Commands;
using Kern.Core;

namespace Kern.Auth;

/// <summary>
/// Installs multi-node cookie authentication, shared Data Protection keys, session revocation,
/// and auth CLI commands as a single <see cref="IKernPackage"/>.
/// Register this package before <c>KernInertiaPackage</c> and <c>KernRealtimePackage</c>
/// so <c>UseKernAuth()</c> populates <c>HttpContext.User</c> before Inertia and SignalR run.
/// </summary>
public sealed class KernAuthPackage : IKernPackage
{
    private readonly Action<KernAuthOptions>? _configure;

    public KernAuthPackage(Action<KernAuthOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernAuthOptions options = new();
            _configure?.Invoke(options);
            KernAuthValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernAuth(_configure));
        app.ConfigureMiddleware(static webApp => webApp.UseKernAuth());

        app.Commands(
            new AuthSessionsCommand(),
            new AuthRevokeCommand(),
            new AuthPruneCommand(),
            new AuthTokensCommand(),
            new AuthTokenRevokeCommand());
    }
}
