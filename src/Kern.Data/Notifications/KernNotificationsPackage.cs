using Kern.Core;

namespace Kern.Data.Notifications;

/// <summary>
/// Installs multi-channel notifications (<c>IKernNotifier</c>, <c>INotificationStore</c>, the built-in
/// <c>database</c> channel, and transactional outbox handler) as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernNotificationsPackage : IKernPackage
{
    private readonly Action<KernNotificationsDataOptions>? _configure;

    public KernNotificationsPackage(Action<KernNotificationsDataOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(registrar =>
        {
            KernNotificationsDataOptions options = new();
            _configure?.Invoke(options);
            foreach (string error in KernNotificationsValidator.CollectErrors(options))
            {
                registrar.AddProblem(error);
            }
        });

        app.ConfigureServices(services => services.AddKernNotifications(_configure));
    }
}
