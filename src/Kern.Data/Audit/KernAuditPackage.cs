using Kern.Core;
using Kern.Core.Audit;
using Kern.Core.Audit.Commands;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data.Audit;

/// <summary>
/// Dependency injection extensions for registering the multi-node Kern audit trail.
/// </summary>
public static class KernAuditExtensions
{
    public static IServiceCollection AddKernAudit(
        this IServiceCollection services,
        Action<KernAuditOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernAuditOptions options = new();
        configure?.Invoke(options);
        KernAuditValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            services.AddSingleton<IAuditStore>(sp => new PostgresAuditStore(
                options.PostgresConnectionString,
                ensureSchemaOnStart: options.EnsureSchemaOnStart,
                useClientClock: false,
                timeProvider: sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<IAuditStore>(sp => new InMemoryAuditStore(
                sp.GetRequiredService<TimeProvider>()));
        }

        services.AddSingleton<IKernAuditLog>(sp => new KernAuditLog(
            sp.GetRequiredService<IAuditStore>(),
            sp.GetRequiredService<KernAuditOptions>(),
            sp.GetRequiredService<TimeProvider>()));

        services.AddScoped<KernAuditSaveChangesInterceptor>();

        return services;
    }
}

/// <summary>
/// Installs the multi-node Kern audit trail (<see cref="IKernAuditLog"/>) backed by PostgreSQL
/// (<see cref="PostgresAuditStore"/>) or <see cref="InMemoryAuditStore"/> for local dev/tests,
/// along with <c>audit:list</c> and <c>audit:prune</c> CLI commands.
/// </summary>
public sealed class KernAuditPackage : IKernPackage
{
    private readonly Action<KernAuditOptions>? _configure;

    public KernAuditPackage(Action<KernAuditOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernAuditOptions options = new();
            _configure?.Invoke(options);
            KernAuditValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernAudit(_configure));
        app.Commands(
            new AuditListCommand(),
            new AuditPruneCommand());
    }
}
