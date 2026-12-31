using Kern.Core;
using Kern.Core.Settings;
using Kern.Core.Settings.Commands;

namespace Kern.Data.Settings;

/// <summary>
/// Installs multi-node strongly-typed settings backed by PostgreSQL (<see cref="PostgresSettingStore"/>)
/// or <see cref="InMemorySettingStore"/>, along with <c>settings:list</c>, <c>settings:get</c>,
/// <c>settings:set</c>, and <c>settings:reset</c> CLI commands.
/// </summary>
public sealed class KernSettingsPackage : IKernPackage
{
    private readonly Action<KernSettingsOptions>? _configure;

    public KernSettingsPackage(Action<KernSettingsOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernSettingsOptions options = new();
            _configure?.Invoke(options);
            KernSettingsValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernSettings(_configure));
        app.Commands(
            new SettingsListCommand(),
            new SettingsGetCommand(),
            new SettingsSetCommand(),
            new SettingsResetCommand());
    }
}
