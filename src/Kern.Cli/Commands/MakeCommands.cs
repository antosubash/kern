using System.Globalization;
using System.Xml;
using Kern.Cli.Scaffolding;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Kern.Cli.Commands;

/// <summary>
/// Shared options for <c>kern make:*</c> scaffolding commands.
/// </summary>
public class MakeCommandSettings : CommandSettings
{
    /// <summary>
    /// Valid C# identifier name for the generated artifact.
    /// </summary>
    [CommandArgument(0, "<name>")]
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// Optional target directory. Defaults to the discovered project directory.
    /// </summary>
    [CommandOption("-o|--output <DIR>")]
    public string? Output { get; init; }

    /// <summary>
    /// Optional explicit path to a <c>.csproj</c> file used to resolve namespace and installed packages.
    /// </summary>
    [CommandOption("-p|--project <PATH>")]
    public string? Project { get; init; }

    /// <summary>
    /// Overwrite existing files if they already exist.
    /// </summary>
    [CommandOption("--force")]
    public bool Force { get; init; }
}

/// <summary>
/// Shared execution logic for all <c>kern make:*</c> commands.
/// </summary>
public abstract class MakeCommandBase : AsyncCommand<MakeCommandSettings>
{
    private readonly IAnsiConsole _console;
    private readonly TimeProvider _timeProvider;
    private readonly MakeArtifactKind _kind;

    protected MakeCommandBase(IAnsiConsole console, TimeProvider timeProvider, MakeArtifactKind kind)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _console = console;
        _timeProvider = timeProvider;
        _kind = kind;
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        MakeCommandSettings settings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        (string? targetDirectory, string? projectPath, string? locationError) = ResolveTarget(settings);
        if (locationError is not null || targetDirectory is null)
        {
            ConsolePanels.WriteError(_console, $"Cannot generate {_kind.ToString().ToUpperInvariant()}", locationError ?? "Unable to resolve target directory.");
            return 1;
        }

        string rootNamespace;
        try
        {
            rootNamespace = MakeScaffolder.ResolveRootNamespace(projectPath, targetDirectory);
        }
        catch (Exception ex) when (ex is XmlException or IOException)
        {
            ConsolePanels.WriteError(_console, "Cannot read project file", $"Failed to parse '{projectPath}': {ex.Message}");
            return 1;
        }

        bool hasKernVerify = MakeScaffolder.HasKernVerifyReference(projectPath);
        MakeRequest request = new(_kind, settings.Name, targetDirectory, rootNamespace, settings.Force, hasKernVerify);

        IReadOnlyList<string> errors = MakeScaffolder.Validate(request);
        if (errors.Count > 0)
        {
            ConsolePanels.WriteError(_console, $"Cannot generate {_kind.ToString().ToUpperInvariant()}", errors);
            return 1;
        }

        long startedAt = _timeProvider.GetTimestamp();
        MakeResult result = await MakeScaffolder.GenerateAsync(request, cancellationToken);
        TimeSpan elapsed = _timeProvider.GetElapsedTime(startedAt);

        RenderResult(result, elapsed);
        return 0;
    }

    private static (string? TargetDirectory, string? ProjectPath, string? Error) ResolveTarget(MakeCommandSettings settings)
    {
        string workingDirectory = Directory.GetCurrentDirectory();

        if (!string.IsNullOrWhiteSpace(settings.Project))
        {
            ProjectDiscoveryResult explicitProject = ProjectLocator.FindProject(workingDirectory, settings.Project);
            if (explicitProject.ProjectPath is null)
            {
                return (null, null, explicitProject.Error);
            }

            string projectDir = Path.GetDirectoryName(explicitProject.ProjectPath) ?? workingDirectory;
            string targetDir = string.IsNullOrWhiteSpace(settings.Output)
                ? projectDir
                : Path.GetFullPath(settings.Output, workingDirectory);
            return (targetDir, explicitProject.ProjectPath, null);
        }

        if (!string.IsNullOrWhiteSpace(settings.Output))
        {
            string outputDir;
            try
            {
                outputDir = Path.GetFullPath(settings.Output, workingDirectory);
            }
            catch (ArgumentException)
            {
                return (null, null, $"Target directory '{settings.Output}' is not a valid path.");
            }

            if (File.Exists(outputDir))
            {
                return (null, null, $"Target path '{outputDir}' already exists as a file.");
            }

            if (Directory.Exists(outputDir))
            {
                string[] projects = Directory.GetFiles(outputDir, "*.csproj", SearchOption.TopDirectoryOnly)
                    .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (projects.Length > 1)
                {
                    return (
                        null,
                        null,
                        $"Multiple .csproj files found in '{outputDir}': {string.Join(", ", projects.Select(Path.GetFileName))}. Specify one with --project.");
                }

                return (outputDir, projects.Length == 1 ? projects[0] : null, null);
            }

            return (outputDir, null, null);
        }

        ProjectDiscoveryResult discovery = ProjectLocator.FindProject(workingDirectory);
        if (discovery.ProjectPath is null)
        {
            return (null, null, discovery.Error);
        }

        string discoveredDir = Path.GetDirectoryName(discovery.ProjectPath) ?? workingDirectory;
        return (discoveredDir, discovery.ProjectPath, null);
    }

    private void RenderResult(MakeResult result, TimeSpan elapsed)
    {
        string body = string.Join(
            Environment.NewLine,
            result.CreatedFiles.Select(static file => $"[green]+[/] {Markup.Escape(file)}"));

        string footer = string.Format(
            CultureInfo.InvariantCulture,
            "[dim]Created {0} file(s) in {1:0} ms[/]",
            result.CreatedFiles.Count,
            elapsed.TotalMilliseconds);

        Panel filesPanel = new(new Markup($"{body}{Environment.NewLine}{Environment.NewLine}{footer}"))
        {
            Header = new PanelHeader($"[bold green] Generated {_kind} [/]"),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Green),
            Padding = new Padding(1, 0, 1, 0),
        };

        _console.Write(filesPanel);
        _console.WriteLine();

        Panel snippetPanel = new(new Markup(Markup.Escape(result.RegistrationSnippet)))
        {
            Header = new PanelHeader("[bold blue] Registration snippet [/]"),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Blue),
            Padding = new Padding(1, 0, 1, 0),
        };

        _console.Write(snippetPanel);
    }
}

/// <summary>
/// Generates a resource handler and verification check/stub.
/// </summary>
public sealed class MakeHandlerCommand : MakeCommandBase
{
    public MakeHandlerCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Handler)
    {
    }
}

/// <summary>
/// Generates a typed <c>IKernJob</c> record and <c>IKernJobHandler&lt;TJob&gt;</c>.
/// </summary>
public sealed class MakeJobCommand : MakeCommandBase
{
    public MakeJobCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Job)
    {
    }
}

/// <summary>
/// Generates a typed <c>IKernWorkflow</c> record and <c>IKernWorkflowHandler&lt;TWorkflow&gt;</c>.
/// </summary>
public sealed class MakeWorkflowCommand : MakeCommandBase
{
    public MakeWorkflowCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Workflow)
    {
    }
}

/// <summary>
/// Generates an <c>IKernPackage</c>, options class, and startup validator.
/// </summary>
public sealed class MakePackageCommand : MakeCommandBase
{
    public MakePackageCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Package)
    {
    }
}

/// <summary>
/// Generates an idempotent <c>IKernSeeder</c> under <c>Data/Seeders/</c>.
/// </summary>
public sealed class MakeSeederCommand : MakeCommandBase
{
    public MakeSeederCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Seeder)
    {
    }
}

/// <summary>
/// Generates a typed <c>IKernEvent</c> record under <c>Events/</c>.
/// </summary>
public sealed class MakeEventCommand : MakeCommandBase
{
    public MakeEventCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Event)
    {
    }
}

/// <summary>
/// Generates a typed <c>IKernEventListener&lt;TEvent&gt;</c> under <c>Listeners/</c>.
/// </summary>
public sealed class MakeListenerCommand : MakeCommandBase
{
    public MakeListenerCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Listener)
    {
    }
}

/// <summary>
/// Generates an immutable <c>KernFactory&lt;T&gt;</c> under <c>Tests/Factories/</c>.
/// </summary>
public sealed class MakeFactoryCommand : MakeCommandBase
{
    public MakeFactoryCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Factory)
    {
    }
}

/// <summary>
/// Generates a fail-closed resource <c>AuthorizationHandler</c> under <c>Authorization/</c>.
/// </summary>
public sealed class MakePolicyCommand : MakeCommandBase
{
    public MakePolicyCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Policy)
    {
    }
}

/// <summary>
/// Generates a multi-channel <c>INotification</c> under <c>Notifications/</c>.
/// </summary>
public sealed class MakeNotificationCommand : MakeCommandBase
{
    public MakeNotificationCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.Notification)
    {
    }
}

/// <summary>
/// Generates a scoped <c>IKernJobMiddleware</c> under <c>Jobs/Middleware/</c>.
/// </summary>
public sealed class MakeJobMiddlewareCommand : MakeCommandBase
{
    public MakeJobMiddlewareCommand(IAnsiConsole console, TimeProvider timeProvider)
        : base(console, timeProvider, MakeArtifactKind.JobMiddleware)
    {
    }
}
