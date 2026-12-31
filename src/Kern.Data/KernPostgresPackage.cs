using Kern.Core;
using Kern.Data.Commands;
using Kern.Data.Seeding;
using Microsoft.EntityFrameworkCore;

namespace Kern.Data;

/// <summary>
/// Installs PostgreSQL EF Core persistence, health checks, and database CLI commands as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernPostgresPackage<TContext> : IKernPackage
    where TContext : DbContext
{
    private readonly Action<KernPostgresOptions> _configure;

    public KernPostgresPackage(Action<KernPostgresOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(registrar =>
        {
            KernPostgresOptions options = new();
            _configure(options);
            foreach (string error in KernPostgresValidator.CollectErrors(options))
            {
                registrar.AddProblem(error);
            }
        });

        app.ConfigureServices(services =>
        {
            services.AddKernPostgres<TContext>(_configure);
            KernPostgresOptions options = new();
            _configure(options);
            services.AddKernSeeders(seeders =>
            {
                foreach (Type type in options.Seeders.SeederTypes)
                {
                    if (!seeders.SeederTypes.Contains(type))
                    {
                        seeders.SeederTypes.Add(type);
                    }
                }
            });
        });
        KernPostgresOptions configuredOptions = new();
        _configure(configuredOptions);

        app.Commands(
            new DbMigrateCommand<TContext>(),
            new DbStatusCommand<TContext>());

        if (configuredOptions.Seeders.SeederTypes.Count > 0)
        {
            app.Commands(new Seeding.DbSeedCommand());
        }
    }
}
