using Kern.Core;
using Kern.Data.Commands;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data;

public static class KernDataExtensions
{
    public static IServiceCollection AddKernPostgres<TContext>(
        this IServiceCollection services,
        Action<KernPostgresOptions> configure)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        KernPostgresOptions options = new();
        configure(options);
        KernPostgresValidator.Validate(options);

        string normalizedConnectionString = ApplyDefaultPerformanceSettings(options.ConnectionString);

        if (options.EnableEntityConventions)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<Conventions.KernEntityConventionsInterceptor>();
        }

        services.TryAddSingleton<Events.KernTransactionEventsInterceptor>();
        services.TryAddScoped<Events.IKernTransactionalEventDispatcher, Events.KernTransactionalEventDispatcher>();

        services.AddDbContextPool<TContext>((serviceProvider, dbOptions) =>
        {
            dbOptions.UseNpgsql(normalizedConnectionString, npgsql =>
            {
                if (options.MaxRetryCount > 0)
                {
                    npgsql.EnableRetryOnFailure(options.MaxRetryCount);
                }

                if (options.CommandTimeoutSeconds.HasValue)
                {
                    npgsql.CommandTimeout(options.CommandTimeoutSeconds.Value);
                }
            });

            if (options.EnableEntityConventions)
            {
                dbOptions.AddInterceptors(serviceProvider.GetRequiredService<Conventions.KernEntityConventionsInterceptor>());
            }

            dbOptions.AddInterceptors(serviceProvider.GetRequiredService<Events.KernTransactionEventsInterceptor>());

            if (options.EnableDetailedErrors)
            {
                dbOptions.EnableDetailedErrors();
            }

            if (options.EnableSensitiveDataLogging)
            {
                dbOptions.EnableSensitiveDataLogging();
            }
        });

        IHealthChecksBuilder healthChecks = services.AddHealthChecks()
            .AddCheck<KernPostgresHealthCheck<TContext>>("postgres", tags: [Kern.Core.Health.KernHealthTags.Ready]);

        if (options.CheckPendingMigrations)
        {
            healthChecks.AddCheck<KernMigrationsHealthCheck<TContext>>(
                "postgres_migrations",
                tags: [Kern.Core.Health.KernHealthTags.Ready]);
        }

        return services;
    }

    public static string ApplyDefaultPerformanceSettings(string connectionString)
    {
        Npgsql.NpgsqlConnectionStringBuilder builder = new(connectionString);
        if (!builder.ShouldSerialize("Max Auto Prepare"))
        {
            builder.MaxAutoPrepare = 64;
            if (!builder.ShouldSerialize("Auto Prepare Min Usages"))
            {
                builder.AutoPrepareMinUsages = 2;
            }
        }

        if (!builder.ShouldSerialize("No Reset On Close"))
        {
            builder.NoResetOnClose = true;
        }

        return builder.ConnectionString;
    }

    public static KernOptions AddKernDatabaseCommands<TContext>(this KernOptions options)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Commands.Add(new DbMigrateCommand<TContext>());
        options.Commands.Add(new DbStatusCommand<TContext>());

        return options;
    }
}
