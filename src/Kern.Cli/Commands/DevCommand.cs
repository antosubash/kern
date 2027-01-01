using System.Diagnostics;
using System.Globalization;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Kern.Cli.Commands;

/// <summary>
/// Options for the <c>kern dev</c> development server command.
/// </summary>
public sealed class DevCommandSettings : CommandSettings
{
    /// <summary>
    /// Optional explicit path to a <c>.csproj</c> file.
    /// </summary>
    [CommandOption("--project <PATH>")]
    public string? Project { get; init; }

    /// <summary>
    /// Disable automatic <c>types:generate</c> regeneration on startup and C# file changes.
    /// </summary>
    [CommandOption("--no-types")]
    public bool NoTypes { get; init; }
}

/// <summary>
/// Runs the ASP.NET Core development server (and Vite concurrently when <c>package.json</c> is present).
/// </summary>
public sealed class DevCommand : AsyncCommand<DevCommandSettings>
{
    private static readonly TimeSpan _typeRegenDebounce = TimeSpan.FromMilliseconds(400);

    private readonly IAnsiConsole _console;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _outputLock = new();

    /// <summary>
    /// Creates a new <see cref="DevCommand"/> with injected terminal and clock services.
    /// </summary>
    public DevCommand(IAnsiConsole console, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _console = console;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        DevCommandSettings settings,
        CancellationToken cancellationToken)
    {
        string currentDirectory = Directory.GetCurrentDirectory();
        ProjectDiscoveryResult discovery = ProjectLocator.FindProject(currentDirectory, settings.Project);
        if (discovery.ProjectPath is null)
        {
            ConsolePanels.WriteError(_console, "Project not found", discovery.Error ?? "Unable to locate a .csproj file.");
            return 1;
        }

        string projectPath = discovery.ProjectPath;
        string projectDirectory = Path.GetDirectoryName(projectPath) ?? currentDirectory;
        bool hasPackageJson = File.Exists(Path.Combine(projectDirectory, "package.json"));
        bool watchTypes = hasPackageJson && !settings.NoTypes && HasTypesGenerateCommand(projectDirectory);
        string modeLabel = hasPackageJson
            ? (watchTypes ? "Inertia / Hybrid + TS auto-sync" : "Inertia / Hybrid")
            : "Blazor SSR (zero Node.js)";

        WriteStartupPanel(Path.GetFileName(projectPath), modeLabel);

        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void OnCancelKeyPress(object? _, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            linkedCts.Cancel();
        }

        Console.CancelKeyPress += OnCancelKeyPress;

        try
        {
            if (watchTypes)
            {
                _ = await RunProcessAsync(
                    CreateTypesGenerateStartInfo(projectPath, projectDirectory),
                    "types",
                    "yellow",
                    linkedCts.Token);
            }

            List<Task<int>> processTasks =
            [
                RunProcessAsync(
                    CreateDotnetWatchStartInfo(projectPath, projectDirectory),
                    "server",
                    "cyan",
                    linkedCts.Token),
            ];

            if (hasPackageJson)
            {
                processTasks.Add(RunProcessAsync(
                    CreateViteStartInfo(projectDirectory),
                    "vite",
                    "magenta",
                    linkedCts.Token));
            }

            Task? typesWatcherTask = watchTypes
                ? WatchAndRegenerateTypesAsync(projectPath, projectDirectory, linkedCts.Token)
                : null;

            Task<int> firstFinished = await Task.WhenAny(processTasks);
            int firstExitCode = await firstFinished;

            if (!linkedCts.IsCancellationRequested)
            {
                await linkedCts.CancelAsync();
            }

            int[] exitCodes = await Task.WhenAll(processTasks);
            if (typesWatcherTask is not null)
            {
                await typesWatcherTask;
            }

            return linkedCts.IsCancellationRequested && cancellationToken.IsCancellationRequested
                ? 0
                : exitCodes.Length > 0 ? exitCodes[0] : firstExitCode;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
        }
    }

    public static bool HasTypesGenerateCommand(string projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
        {
            return false;
        }

        string commandsDir = Path.Combine(projectDirectory, "Commands");
        if (!Directory.Exists(commandsDir))
        {
            return false;
        }

        foreach (string file in Directory.EnumerateFiles(commandsDir, "*.cs", SearchOption.AllDirectories))
        {
            string content = File.ReadAllText(file);
            if (content.Contains("\"types:generate\"", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static bool ShouldTriggerTypeRegeneration(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        if (!relativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        return !normalized.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) &&
               !normalized.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) &&
               !normalized.StartsWith("node_modules/", StringComparison.OrdinalIgnoreCase) &&
               !normalized.StartsWith("wwwroot/", StringComparison.OrdinalIgnoreCase) &&
               !normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase) &&
               !normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
    }

    public static ProcessStartInfo CreateTypesGenerateStartInfo(string projectPath, string workingDirectory)
    {
        ProcessStartInfo startInfo = new("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--no-launch-profile");
        startInfo.ArgumentList.Add("--project");
        startInfo.ArgumentList.Add(projectPath);
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add("types:generate");
        return startInfo;
    }

    private async Task WatchAndRegenerateTypesAsync(
        string projectPath,
        string projectDirectory,
        CancellationToken cancellationToken)
    {
        using SemaphoreSlim signal = new(0, 1);
        using FileSystemWatcher watcher = new(projectDirectory, "*.cs")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            EnableRaisingEvents = true,
        };

        void OnChanged(object? _, FileSystemEventArgs e)
        {
            if (ShouldTriggerTypeRegeneration(e.Name))
            {
                try
                {
                    if (signal.CurrentCount == 0)
                    {
                        signal.Release();
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Watcher shutting down.
                }
            }
        }

        watcher.Changed += OnChanged;
        watcher.Created += OnChanged;
        watcher.Renamed += OnChanged;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await signal.WaitAsync(cancellationToken);
                await Task.Delay(_typeRegenDebounce, _timeProvider, cancellationToken);
                while (signal.CurrentCount > 0)
                {
                    await signal.WaitAsync(0, cancellationToken);
                }

                _ = await RunProcessAsync(
                    CreateTypesGenerateStartInfo(projectPath, projectDirectory),
                    "types",
                    "yellow",
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Ctrl+C / dev shutdown.
        }
        finally
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnChanged;
            watcher.Created -= OnChanged;
            watcher.Renamed -= OnChanged;
        }
    }

    private void WriteStartupPanel(string projectFileName, string modeLabel)
    {
        string startedAt = _timeProvider.GetUtcNow().ToString("HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        string body = string.Join(
            Environment.NewLine,
            [
                $"[bold]Project:[/] {Markup.Escape(projectFileName)}",
                $"[bold]Mode:[/]    {Markup.Escape(modeLabel)}",
                $"[bold]Started:[/] {Markup.Escape(startedAt)}",
                "[dim]Press Ctrl+C to stop.[/]",
            ]);

        Panel panel = new(new Markup(body))
        {
            Header = new PanelHeader("[bold cyan] Kern Dev Server [/]"),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Cyan1),
            Padding = new Padding(1, 0, 1, 0),
        };

        _console.Write(panel);
    }

    private static ProcessStartInfo CreateDotnetWatchStartInfo(string projectPath, string workingDirectory)
    {
        ProcessStartInfo startInfo = new("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("watch");
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--project");
        startInfo.ArgumentList.Add(projectPath);
        return startInfo;
    }

    private static ProcessStartInfo CreateViteStartInfo(string workingDirectory)
    {
        string executable = OperatingSystem.IsWindows() ? "npm.cmd" : "npm";
        ProcessStartInfo startInfo = new(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("dev");
        return startInfo;
    }

    private async Task<int> RunProcessAsync(
        ProcessStartInfo startInfo,
        string prefix,
        string color,
        CancellationToken cancellationToken)
    {
        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start '{startInfo.FileName}'.");

        await using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => TerminateProcess((Process)state!),
            process);

        Task stdoutTask = ForwardStreamAsync(process.StandardOutput, prefix, color, cancellationToken);
        Task stderrTask = ForwardStreamAsync(process.StandardError, prefix, "red", cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            TerminateProcess(process);
        }

        await Task.WhenAll(stdoutTask, stderrTask);
        return process.HasExited ? process.ExitCode : 0;
    }

    private async Task ForwardStreamAsync(
        StreamReader reader,
        string prefix,
        string color,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null)
            {
                break;
            }

            lock (_outputLock)
            {
                _console.MarkupLine($"[{color}][[{Markup.Escape(prefix)}]][/] {Markup.Escape(line)}");
            }
        }
    }

    private static void TerminateProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited between HasExited and Kill.
        }
    }
}
