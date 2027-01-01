using System.Collections.Frozen;
using System.Reflection;
using Kern.Cli.Commands;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Kern.Cli;

/// <summary>
/// Entry point coordinator for the <c>kern</c> CLI with injectable console and clock dependencies.
/// </summary>
public static class KernCliApp
{
    private static readonly FrozenSet<string> _builtInCommands = FrozenSet.ToFrozenSet(
        [
            "new",
            "dev",
            "info",
            "verify",
            "make:handler",
            "make:job",
            "make:workflow",
            "make:package",
            "make:seeder",
            "make:event",
            "make:listener",
            "make:factory",
            "make:policy",
            "make:notification",
            "make:job-middleware",
            "-h",
            "--help",
            "-v",
            "--version",
            "help",
        ],
        StringComparer.Ordinal);

    /// <summary>
    /// Runs the Kern CLI using the supplied console and time provider.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        IAnsiConsole console,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default) =>
        await RunAsync(args, console, timeProvider, processRunner: null, cancellationToken);

    public static async Task<int> RunAsync(
        string[] args,
        IAnsiConsole console,
        TimeProvider timeProvider,
        IProcessCommandRunner? processRunner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (args.Length > 0 && !_builtInCommands.Contains(args[0]))
        {
            return await PassthroughRunner.RunAsync(args, console, cancellationToken);
        }

        string[] effectiveArgs = args.Length == 1 && string.Equals(args[0], "help", StringComparison.Ordinal)
            ? ["--help"]
            : args;

        KernTypeRegistrar registrar = new();
        registrar.RegisterInstance(typeof(IAnsiConsole), console);
        registrar.RegisterInstance(typeof(TimeProvider), timeProvider);
        registrar.RegisterInstance(typeof(IProcessCommandRunner), processRunner ?? new SystemProcessCommandRunner());

        CommandApp app = new(registrar);
        app.Configure(config =>
        {
            config.SetApplicationName("kern");
            config.SetApplicationVersion(GetVersion());
            config.ConfigureConsole(console);
            config.Settings.StrictParsing = true;
            config.UseStrictParsing();

            config.AddCommand<NewCommand>("new")
                .WithDescription("Scaffold a new Kern .NET 11 application")
                .WithExample("new", "my-app", "--template", "ssr")
                .WithExample("new", "my-app", "--template", "inertia", "--with-postgres", "--with-auth");

            config.AddCommand<MakeHandlerCommand>("make:handler")
                .WithDescription("Generate a resource handler and verification check")
                .WithExample("make:handler", "Orders")
                .WithExample("make:handler", "Orders", "--force");

            config.AddCommand<MakeJobCommand>("make:job")
                .WithDescription("Generate a typed IKernJob record and handler")
                .WithExample("make:job", "SendWelcome");

            config.AddCommand<MakeWorkflowCommand>("make:workflow")
                .WithDescription("Generate a typed IKernWorkflow record and handler")
                .WithExample("make:workflow", "OrderApproval");

            config.AddCommand<MakePackageCommand>("make:package")
                .WithDescription("Generate an IKernPackage with options and startup validator")
                .WithExample("make:package", "Billing");

            config.AddCommand<MakeSeederCommand>("make:seeder")
                .WithDescription("Generate an idempotent IKernSeeder under Data/Seeders/")
                .WithExample("make:seeder", "DemoTasks");

            config.AddCommand<MakeEventCommand>("make:event")
                .WithDescription("Generate a typed IKernEvent record under Events/")
                .WithExample("make:event", "OrderPlaced");

            config.AddCommand<MakeListenerCommand>("make:listener")
                .WithDescription("Generate a typed IKernEventListener<TEvent> under Listeners/")
                .WithExample("make:listener", "SendOrderReceipt");

            config.AddCommand<MakeFactoryCommand>("make:factory")
                .WithDescription("Generate an immutable KernFactory<T> under Tests/Factories/")
                .WithExample("make:factory", "Order");

            config.AddCommand<MakePolicyCommand>("make:policy")
                .WithDescription("Generate a fail-closed resource AuthorizationHandler under Authorization/")
                .WithExample("make:policy", "Order");

            config.AddCommand<MakeNotificationCommand>("make:notification")
                .WithDescription("Generate a multi-channel INotification under Notifications/")
                .WithExample("make:notification", "OrderShipped");

            config.AddCommand<MakeJobMiddlewareCommand>("make:job-middleware")
                .WithDescription("Generate a scoped IKernJobMiddleware under Jobs/Middleware/")
                .WithExample("make:job-middleware", "AuditLogging");

            config.AddCommand<DevCommand>("dev")
                .WithDescription("Run the development server (and Vite when present)")
                .WithExample("dev")
                .WithExample("dev", "--project", "MyApp.csproj");

            config.AddCommand<InfoCommand>("info")
                .WithDescription("Display Kern, .NET SDK, and project diagnostics");

            config.AddCommand<VerifyCliCommand>("verify")
                .WithDescription("Run build, format, frontend, auth matrix, and feature verification checks")
                .WithExample("verify")
                .WithExample("verify", "--feature", "auth", "--json")
                .WithExample("verify", "--app-only", "--no-browser");
        });

        try
        {
            return await app.RunAsync(effectiveArgs, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
    }

    internal static string GetVersion()
    {
        Assembly assembly = typeof(KernCliApp).Assembly;
        AssemblyInformationalVersionAttribute? infoAttr =
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion))
        {
            return infoAttr.InformationalVersion;
        }

        return assembly.GetName().Version?.ToString() ?? "0.0.1";
    }

    internal static string GetPackageVersion()
    {
        string version = GetVersion().Trim();
        int metadataIndex = version.IndexOf('+', StringComparison.Ordinal);
        if (metadataIndex >= 0)
        {
            version = version[..metadataIndex].Trim();
        }

        return string.IsNullOrWhiteSpace(version) ? "0.0.1" : version;
    }
}
