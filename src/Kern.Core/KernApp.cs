using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Core.Commands;
using Kern.Core.Health;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Validation;
using Spectre.Console;

namespace Kern.Core;

public static class KernApp
{
    public static WebApplication Build(string[] args, KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(options);

        KernAppRoleResolver.ExtractCliRole(args, out KernAppRole? cliRole, out string[] remainingArgs, out IReadOnlyList<string> roleErrors);
        return BuildInternal(remainingArgs, options, cliRole, roleErrors);
    }

    public static IReadOnlyList<IKernCommand> GetAllCommands(KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        IConfiguration configuration = KernPackagePipeline.CreateFallbackConfiguration(options);
        KernPackageRegistrationResult registration = KernPackagePipeline.Execute(options, configuration, environment: null);
        return MergeCommands(registration.Registrar, options);
    }

    public static async Task<int> RunAsync(
        string[] args,
        KernOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(options);

        KernAppRole? cliRole = null;
        string[] remainingArgs = args;
        IReadOnlyList<string> roleErrors = [];
        if (ShouldStartServer(args))
        {
            KernAppRoleResolver.ExtractCliRole(args, out cliRole, out remainingArgs, out roleErrors);
        }

        if (ShouldStartServer(remainingArgs))
        {
            string[] hostArgs = remainingArgs.Length > 0 && string.Equals(remainingArgs[0], "serve", StringComparison.OrdinalIgnoreCase)
                ? remainingArgs[1..]
                : remainingArgs;

            await using WebApplication serverApp = BuildInternal(hostArgs, options, cliRole, roleErrors);
            await HostingAbstractionsHostExtensions.RunAsync(serverApp, cancellationToken);
            return 0;
        }

        WebApplicationBuilder builder = CreateBuilder([], options);
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Infrastructure", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);

        List<string> allRoleErrors = [.. roleErrors];
        KernAppRole resolvedRole = KernAppRoleResolver.Resolve(
            cliRole,
            builder.Configuration,
            options.Role,
            allRoleErrors,
            hasCliRoleError: roleErrors.Count > 0);

        (KernPackageRegistrationResult registration, List<string> errors) =
            KernStartupValidator.CollectValidationErrors(
                options,
                builder.Configuration,
                builder.Environment,
                resolvedRole,
                allRoleErrors);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }

        string commandName = remainingArgs[0];
        string[] commandArgs = remainingArgs[1..];
        IAnsiConsole console = options.Console ?? AnsiConsole.Console;
        IReadOnlyList<IKernCommand> allCommands = MergeCommands(registration.Registrar, options);

        IKernCommand? command = allCommands.FirstOrDefault(
            candidate => string.Equals(candidate.Name, commandName, StringComparison.OrdinalIgnoreCase));

        if (command is null)
        {
            WriteUnknownCommandPanel(console, commandName);
            return 1;
        }

        await using WebApplication app = BuildFromPrepared(builder, registration, errors, options, resolvedRole);

        KernCommandContext context = new(
            app,
            commandArgs,
            console,
            allCommands,
            options.TimeProvider ?? TimeProvider.System,
            options);

        return await command.ExecuteAsync(context, cancellationToken);
    }

    private static WebApplication BuildInternal(
        string[] args,
        KernOptions options,
        KernAppRole? cliRole,
        IReadOnlyList<string> roleErrors)
    {
        WebApplicationBuilder builder = CreateBuilder(args, options);
        List<string> allRoleErrors = [.. roleErrors];
        KernAppRole resolvedRole = KernAppRoleResolver.Resolve(
            cliRole,
            builder.Configuration,
            options.Role,
            allRoleErrors,
            hasCliRoleError: roleErrors.Count > 0);

        (KernPackageRegistrationResult registration, List<string> errors) =
            KernStartupValidator.CollectValidationErrors(
                options,
                builder.Configuration,
                builder.Environment,
                resolvedRole,
                allRoleErrors);

        return BuildFromPrepared(builder, registration, errors, options, resolvedRole);
    }

    private static WebApplicationBuilder CreateBuilder(string[] args, KernOptions options)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        if (options.Configuration is not null)
        {
            builder.Configuration.AddConfiguration(options.Configuration);
        }

        return builder;
    }

    private static WebApplication BuildFromPrepared(
        WebApplicationBuilder builder,
        KernPackageRegistrationResult registration,
        List<string> errors,
        KernOptions options,
        KernAppRole resolvedRole)
    {
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }

        KernPackageRegistrar registrar = registration.Registrar;
        bool runsWeb = resolvedRole.RunsWeb();

        TimeProvider timeProvider = options.TimeProvider ?? TimeProvider.System;
        builder.Services.AddSingleton(timeProvider);
        builder.Services.TryAddSingleton(new KernRuntimeRole(resolvedRole));
        builder.Services.AddHealthChecks();
        builder.Services.AddValidation();
        builder.Services.AddOptions<ValidationOptions>()
            .PostConfigure(static validationOptions => SometimesValidatableInfoResolver.Install(validationOptions));
        builder.Services.ConfigureHttpJsonOptions(static jsonOptions =>
        {
            jsonOptions.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            jsonOptions.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            SometimesJsonConverterFactory.Configure(jsonOptions.SerializerOptions);
        });

        if (options.ShutdownTimeout is { } shutdownTimeout)
        {
            builder.Services.Configure<HostOptions>(hostOptions => hostOptions.ShutdownTimeout = shutdownTimeout);
        }

        if (runsWeb && options.EnableRazorComponents)
        {
            builder.Services.AddRazorComponents();
        }

        foreach (Action<WebApplicationBuilder> configureBuilder in registrar.BuilderCallbacks)
        {
            RunCollectingStartupErrors(() => configureBuilder(builder), errors);
        }

        if (options.ConfigureBuilder is not null)
        {
            RunCollectingStartupErrors(() => options.ConfigureBuilder(builder), errors);
        }

        foreach (Action<IServiceCollection> configureServices in registrar.ServiceCallbacks)
        {
            RunCollectingStartupErrors(() => configureServices(builder.Services), errors);
        }

        if (options.ConfigureServices is not null)
        {
            RunCollectingStartupErrors(() => options.ConfigureServices(builder.Services), errors);
        }

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }

        foreach ((Type builderType, object instance) in registrar.RegisteredBuilders)
        {
            builder.Services.TryAdd(ServiceDescriptor.Singleton(builderType, instance));
        }

        WebApplication app = builder.Build();

        if (runsWeb)
        {
            if (options.EnableStaticAssets)
            {
                app.MapStaticAssets();
            }

            app.UseKernPackageAssets(registrar.RegisteredAssets);

            foreach (Action<WebApplication> configureMiddleware in registrar.MiddlewareCallbacks)
            {
                configureMiddleware(app);
            }

            options.ConfigureMiddleware?.Invoke(app);
        }

        if (options.HealthPath is not null)
        {
            app.MapHealthChecks(options.HealthPath, new HealthCheckOptions
            {
                Predicate = static registration =>
                    registration.Tags.Contains(KernHealthTags.Live, StringComparer.OrdinalIgnoreCase),
                ResultStatusCodes =
                {
                    [HealthStatus.Healthy] = StatusCodes.Status200OK,
                    [HealthStatus.Degraded] = StatusCodes.Status200OK,
                    [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
                },
            });
        }

        if (options.ReadinessPath is not null)
        {
            app.MapHealthChecks(options.ReadinessPath, new HealthCheckOptions
            {
                Predicate = static registration =>
                    registration.Tags.Contains(KernHealthTags.Ready, StringComparer.OrdinalIgnoreCase),
                ResponseWriter = KernReadinessResponseWriter.WriteAsync,
                ResultStatusCodes =
                {
                    [HealthStatus.Healthy] = StatusCodes.Status200OK,
                    [HealthStatus.Degraded] = StatusCodes.Status200OK,
                    [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
                },
            });
        }

        if (runsWeb)
        {
            foreach (Action<IEndpointRouteBuilder> mapBare in registrar.BareRoutes)
            {
                mapBare(app);
            }

            options.Routes.Bare?.Invoke(app);

            foreach (Action<IEndpointRouteBuilder> mapWeb in registrar.WebRoutes)
            {
                mapWeb(app);
            }

            options.Routes.Web?.Invoke(app);

            if (registrar.ApiRoutes.Count > 0 || options.Routes.Api is not null)
            {
                RouteGroupBuilder apiGroup = app.MapGroup(options.Routes.ApiPrefix);
                foreach (Action<IEndpointRouteBuilder> mapApi in registrar.ApiRoutes)
                {
                    mapApi(apiGroup);
                }

                options.Routes.Api?.Invoke(apiGroup);
            }
        }

        List<string> postRouteErrors = [.. Authorization.KernAuthorizationStartupValidator.CollectErrors(app, options.Authorization)];
        postRouteErrors.AddRange(Features.KernFeatureFlagsStartupValidator.CollectErrors(app));
        postRouteErrors.AddRange(Permissions.KernPermissionsStartupValidator.CollectErrors(app));
        if (resolvedRole != KernAppRole.Worker)
        {
            postRouteErrors.AddRange(Routing.KernRoutesStartupValidator.CollectErrors(app, options.Routes));
        }
        if (postRouteErrors.Count > 0)
        {
            throw new KernStartupException(postRouteErrors);
        }

        return app;
    }

    private static void RunCollectingStartupErrors(Action action, List<string> errors)
    {
        try
        {
            action();
        }
        catch (KernStartupException startupException)
        {
            errors.AddRange(startupException.Errors);
        }
    }

    private static IReadOnlyList<IKernCommand> MergeCommands(KernPackageRegistrar registrar, KernOptions options)
    {
        Dictionary<string, IKernCommand> commandsByName = new(StringComparer.OrdinalIgnoreCase)
        {
            ["serve"] = new ServeCommand(),
            ["list"] = new ListCommand(),
            ["route:list"] = new RouteListCommand(),
            ["doctor"] = new DoctorCommand(),
        };

        foreach (IKernCommand packageCommand in registrar.RegisteredCommands)
        {
            commandsByName[packageCommand.Name] = packageCommand;
        }

        foreach (IKernCommand appCommand in options.Commands)
        {
            if (appCommand is not null && !string.IsNullOrWhiteSpace(appCommand.Name))
            {
                commandsByName[appCommand.Name] = appCommand;
            }
        }

        return [.. commandsByName.Values.OrderBy(static command => command.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static bool ShouldStartServer(string[] args)
    {
        if (args.Length == 0)
        {
            return true;
        }

        string first = args[0];
        return first.StartsWith("--", StringComparison.Ordinal)
            || string.Equals(first, "serve", StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteUnknownCommandPanel(IAnsiConsole console, string commandName)
    {
        string escaped = Markup.Escape(commandName);
        Panel panel = new Panel(
            new Markup($"Command [bold red]'{escaped}'[/] is not defined.\nRun [green]list[/] to see available commands."))
        {
            Header = new PanelHeader(" Unknown Command "),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Red),
            Padding = new Padding(1, 0, 1, 0)
        };

        console.Write(panel);
    }
}
