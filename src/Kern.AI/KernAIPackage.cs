using Kern.AI.Commands;
using Kern.Core;

namespace Kern.AI;

/// <summary>
/// Installs AI agent orchestration, session storage, MCP tool discovery,
/// and AI inspection CLI commands as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernAIPackage : IKernPackage
{
    private readonly Action<KernAIOptions> _configure;

    public KernAIPackage()
        : this(static _ => { })
    {
    }

    public KernAIPackage(Action<KernAIOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernAIOptions options = new();
            _configure(options);
            KernAIValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernAI(_configure));

        app.Commands(
            new AIAgentsCommand(),
            new AIToolsCommand(),
            new AISessionsCommand());
    }
}
