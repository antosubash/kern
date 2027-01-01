using System.Globalization;
using System.Text.RegularExpressions;
using Kern.Cli.Scaffolding;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Kern.Cli.Commands;

/// <summary>
/// Options for the <c>kern new</c> scaffolding command.
/// </summary>
public sealed class NewCommandSettings : CommandSettings
{
    /// <summary>
    /// Name of the application to scaffold.
    /// </summary>
    [CommandArgument(0, "<name>")]
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// Template to generate (<c>ssr</c> or <c>inertia</c>).
    /// </summary>
    [CommandOption("-t|--template <TEMPLATE>")]
    public string? Template { get; init; }

    /// <summary>
    /// Optional target directory. Defaults to <c>./&lt;name&gt;</c>.
    /// </summary>
    [CommandOption("-o|--output <DIR>")]
    public string? Output { get; init; }

    /// <summary>
    /// Overwrite files when the target directory is not empty.
    /// </summary>
    [CommandOption("--force")]
    public bool Force { get; init; }

    /// <summary>
    /// Wire <c>Kern.Data</c> and generate a starter <c>AppDbContext</c>.
    /// </summary>
    [CommandOption("--with-postgres")]
    public bool WithPostgres { get; init; }

    /// <summary>
    /// Wire <c>Kern.Auth</c> and generate a starter authenticated <c>/api/auth/me</c> handler.
    /// </summary>
    [CommandOption("--with-auth")]
    public bool WithAuth { get; init; }

    /// <summary>
    /// Wire <c>Kern.Jobs</c> and generate a starter <c>WelcomeJob</c>.
    /// </summary>
    [CommandOption("--with-jobs")]
    public bool WithJobs { get; init; }

    /// <summary>
    /// Wire <c>Kern.Realtime</c> with public and authenticated channel registrations.
    /// </summary>
    [CommandOption("--with-realtime")]
    public bool WithRealtime { get; init; }

    /// <summary>
    /// Wire <c>Kern.AI</c> with a zero-key <c>StarterChatClient</c>.
    /// </summary>
    [CommandOption("--with-ai")]
    public bool WithAI { get; init; }

    /// <summary>
    /// Wire <c>Kern.Redis</c> when <c>REDIS_URL</c> is configured.
    /// </summary>
    [CommandOption("--with-redis")]
    public bool WithRedis { get; init; }

    /// <summary>
    /// Wire <c>Kern.Storage</c> with safe defaults and in-memory development driver.
    /// </summary>
    [CommandOption("--with-storage")]
    public bool WithStorage { get; init; }

    /// <summary>
    /// Wire <c>Kern.Mail</c> with queued dispatch and in-memory development transport.
    /// </summary>
    [CommandOption("--with-mail")]
    public bool WithMail { get; init; }

    /// <summary>
    /// Wire fail-closed <c>Kern.Admin</c> operational dashboard and <c>KernAdmin</c> policy.
    /// </summary>
    [CommandOption("--with-admin")]
    public bool WithAdmin { get; init; }

    /// <summary>
    /// Optional starter preset (<c>minimal</c> or <c>full</c>).
    /// </summary>
    [CommandOption("--preset <PRESET>")]
    public string? Preset { get; init; }
}

/// <summary>
/// Scaffolds a new Kern .NET 11 application.
/// </summary>
public sealed partial class NewCommand : AsyncCommand<NewCommandSettings>
{
    private readonly IAnsiConsole _console;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Creates a new <see cref="NewCommand"/> with injected terminal and clock services.
    /// </summary>
    public NewCommand(IAnsiConsole console, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _console = console;
        _timeProvider = timeProvider;
    }

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeNameSegmentPattern();

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        NewCommandSettings settings,
        CancellationToken cancellationToken)
    {
        string template = ResolveTemplate(settings.Template);
        string targetDirectory = ResolveTargetDirectory(settings);

        List<string> presetErrors = [];
        ScaffoldFeatures features = ResolveFeatures(settings, presetErrors);

        ScaffoldRequest request = new(settings.Name, template, targetDirectory, settings.Force, features);
        List<string> errors = [.. presetErrors, .. ProjectScaffolder.Validate(request)];
        if (errors.Count > 0)
        {
            ConsolePanels.WriteError(_console, "Cannot scaffold project", errors);
            return 1;
        }

        long startedAt = _timeProvider.GetTimestamp();
        ScaffoldResult result = await _console.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync(
                $"Scaffolding [bold]{Markup.Escape(settings.Name)}[/] ({Markup.Escape(template.ToUpperInvariant())})...",
                _ => ProjectScaffolder.ScaffoldAsync(request, cancellationToken));

        TimeSpan elapsed = _timeProvider.GetElapsedTime(startedAt);
        RenderSummary(settings.Name, template, result, elapsed);
        return 0;
    }

    private string ResolveTemplate(string? requestedTemplate)
    {
        if (requestedTemplate is not null)
        {
            return requestedTemplate;
        }

        if (!_console.Profile.Capabilities.Interactive)
        {
            return "ssr";
        }

        SelectionPrompt<string> prompt = new SelectionPrompt<string>()
            .Title("Select a [bold]Kern[/] rendering template:")
            .AddChoices("ssr", "inertia")
            .UseConverter(static choice => choice switch
            {
                "ssr" => "ssr — Blazor SSR (minimal JS & CSS, zero Node.js)",
                "inertia" => "inertia — Inertia v3 + React 19 + TypeScript 7 + Vite 8",
                _ => choice,
            });

        return _console.Prompt(prompt);
    }

    private static ScaffoldFeatures ResolveFeatures(NewCommandSettings settings, List<string> errors)
    {
        ScaffoldFeatures baseFeatures = ScaffoldFeatures.None;

        if (settings.Preset is not null)
        {
            string normalized = settings.Preset.Trim();
            if (string.Equals(normalized, "full", StringComparison.OrdinalIgnoreCase))
            {
                baseFeatures = ScaffoldFeatures.Full;
            }
            else if (string.Equals(normalized, "minimal", StringComparison.OrdinalIgnoreCase))
            {
                baseFeatures = ScaffoldFeatures.None;
            }
            else
            {
                errors.Add($"Unsupported preset '{settings.Preset}'. Supported presets are 'minimal' and 'full'.");
            }
        }

        return new ScaffoldFeatures(
            Postgres: baseFeatures.Postgres || settings.WithPostgres,
            Auth: baseFeatures.Auth || settings.WithAuth,
            Jobs: baseFeatures.Jobs || settings.WithJobs,
            Realtime: baseFeatures.Realtime || settings.WithRealtime,
            AI: baseFeatures.AI || settings.WithAI,
            Redis: baseFeatures.Redis || settings.WithRedis,
            Storage: baseFeatures.Storage || settings.WithStorage,
            Mail: baseFeatures.Mail || settings.WithMail,
            Admin: baseFeatures.Admin || settings.WithAdmin);
    }

    private static string ResolveTargetDirectory(NewCommandSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Output))
        {
            return Path.GetFullPath(settings.Output);
        }

        // Avoid constructing a bogus path error when Name itself contains traversal or invalid characters.
        if (string.IsNullOrWhiteSpace(settings.Name) ||
            settings.Name.Contains("..", StringComparison.Ordinal) ||
            settings.Name.Contains('/', StringComparison.Ordinal) ||
            settings.Name.Contains('\\', StringComparison.Ordinal) ||
            !SafeNameSegmentPattern().IsMatch(settings.Name))
        {
            return Path.Combine(Directory.GetCurrentDirectory(), ".kern-invalid-target");
        }

        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), settings.Name));
    }

    private void RenderSummary(string projectName, string template, ScaffoldResult result, TimeSpan elapsed)
    {
        Tree tree = new($"[bold green]{Markup.Escape(projectName)}/[/]");
        Dictionary<string, TreeNode> directoryNodes = new(StringComparer.Ordinal);

        foreach (string relativePath in result.CreatedFiles)
        {
            string[] segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            IHasTreeNodes parent = tree;
            string currentPath = string.Empty;

            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                bool isFile = i == segments.Length - 1;
                currentPath = currentPath.Length == 0 ? segment : $"{currentPath}/{segment}";

                if (isFile)
                {
                    parent.AddNode(Markup.Escape(segment));
                }
                else
                {
                    if (!directoryNodes.TryGetValue(currentPath, out TreeNode? node))
                    {
                        node = parent.AddNode($"[blue]{Markup.Escape(segment)}/[/]");
                        directoryNodes[currentPath] = node;
                    }

                    parent = node;
                }
            }
        }

        _console.Write(tree);
        _console.WriteLine();

        bool isInertia = string.Equals(template.Trim(), "inertia", StringComparison.OrdinalIgnoreCase);
        string relativeDir = Path.GetRelativePath(Directory.GetCurrentDirectory(), result.TargetDirectory);
        string cdTarget = string.IsNullOrWhiteSpace(relativeDir) ? projectName : relativeDir;

        List<string> nextSteps =
        [
            $"cd {Markup.Escape(cdTarget)}",
        ];

        if (isInertia)
        {
            nextSteps.Add("npm install");
        }

        nextSteps.Add("kern dev");

        string footer = string.Format(
            CultureInfo.InvariantCulture,
            "[dim]Created {0} files in {1:0} ms[/]",
            result.CreatedFiles.Count,
            elapsed.TotalMilliseconds);

        Panel panel = new(new Markup($"{string.Join(Environment.NewLine, nextSteps)}{Environment.NewLine}{Environment.NewLine}{footer}"))
        {
            Header = new PanelHeader("[bold green] Next steps [/]"),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Green),
            Padding = new Padding(1, 0, 1, 0),
        };

        _console.Write(panel);
    }
}
