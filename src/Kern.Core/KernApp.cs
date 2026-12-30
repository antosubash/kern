using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Core.Commands;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spectre.Console;

namespace Kern.Core;

public static class KernApp
{
    public static WebApplication Build(string[] args, KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(options);

        KernStartupValidator.Validate(options);

        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        TimeProvider timeProvider = options.TimeProvider ?? TimeProvider.System;
        builder.Services.AddSingleton(timeProvider);
        builder.Services.AddHealthChecks();
        builder.Services.AddValidation();
        builder.Services.ConfigureHttpJsonOptions(static jsonOptions =>
        {
            jsonOptions.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            jsonOptions.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        });

        if (options.EnableRazorComponents)
        {
            builder.Services.AddRazorComponents();
        }

        options.ConfigureBuilder?.Invoke(builder);
        options.ConfigureServices?.Invoke(builder.Services);

        WebApplication app = builder.Build();

        if (options.EnableStaticAssets)
        {
            app.MapStaticAssets();
        }

        options.ConfigureMiddleware?.Invoke(app);

        if (options.HealthPath is not null)
        {
            app.MapHealthChecks(options.HealthPath);
        }

        options.Routes.Web?.Invoke(app);

        if (options.Routes.Api is not null)
        {
            RouteGroupBuilder apiGroup = app.MapGroup(options.Routes.ApiPrefix);
            options.Routes.Api(apiGroup);
        }

        return app;
    }

    public static IReadOnlyList<IKernCommand> GetAllCommands(KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<IKernCommand> commands =
        [
            new ServeCommand(),
            new ListCommand(),
            new RouteListCommand(),
            .. options.Commands
        ];

        return [.. commands.OrderBy(static command => command.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public static async Task<int> RunAsync(
        string[] args,
        KernOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(options);

        KernStartupValidator.Validate(options);

        if (ShouldStartServer(args))
        {
            string[] hostArgs = args.Length > 0 && string.Equals(args[0], "serve", StringComparison.OrdinalIgnoreCase)
                ? args[1..]
                : args;

            await using WebApplication serverApp = Build(hostArgs, options);
            await HostingAbstractionsHostExtensions.RunAsync(serverApp, cancellationToken);
            return 0;
        }

        string commandName = args[0];
        string[] commandArgs = args[1..];
        IAnsiConsole console = options.Console ?? AnsiConsole.Console;
        IReadOnlyList<IKernCommand> allCommands = GetAllCommands(options);

        IKernCommand? command = allCommands.FirstOrDefault(
            candidate => string.Equals(candidate.Name, commandName, StringComparison.OrdinalIgnoreCase));

        if (command is null)
        {
            WriteUnknownCommandPanel(console, commandName);
            return 1;
        }

        await using WebApplication app = Build([], options);

        KernCommandContext context = new(
            app,
            commandArgs,
            console,
            allCommands,
            options.TimeProvider ?? TimeProvider.System,
            options);

        return await command.ExecuteAsync(context, cancellationToken);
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
