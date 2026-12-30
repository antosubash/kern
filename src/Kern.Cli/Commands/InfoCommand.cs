using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Kern.Cli.Commands;

/// <summary>
/// Options for the <c>kern info</c> diagnostics command.
/// </summary>
public sealed class InfoCommandSettings : CommandSettings
{
}

/// <summary>
/// Displays Kern CLI, .NET runtime/SDK, platform, and current project diagnostics.
/// </summary>
public sealed class InfoCommand : AsyncCommand<InfoCommandSettings>
{
    private readonly IAnsiConsole _console;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Creates a new <see cref="InfoCommand"/> with injected terminal and clock services.
    /// </summary>
    public InfoCommand(IAnsiConsole console, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _console = console;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        InfoCommandSettings settings,
        CancellationToken cancellationToken)
    {
        string workingDirectory = Directory.GetCurrentDirectory();
        ProjectDiscoveryResult discovery = ProjectLocator.FindProject(workingDirectory);
        string projectDirectory = discovery.ProjectPath is not null
            ? Path.GetDirectoryName(discovery.ProjectPath) ?? workingDirectory
            : workingDirectory;

        string sdkVersion = await TryReadDotnetSdkVersionAsync(cancellationToken);
        string psqlStatus = FindExecutableOnPath("psql") is { } psqlPath
            ? $"Available ({psqlPath})"
            : "Not found on PATH";

        string projectLabel = discovery.ProjectPath is not null
            ? Path.GetFileName(discovery.ProjectPath)
            : "None";

        string renderingMode = discovery.ProjectPath is not null
            ? ProjectLocator.DetectRenderingMode(projectDirectory)
            : "Unknown";

        string frontend = ProjectLocator.DescribeFrontend(projectDirectory);
        string timestamp = _timeProvider.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

        Panel header = new(new Markup("[bold]Kern CLI[/] [dim]· Diagnostics & environment summary[/]"))
        {
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Cyan1),
            Padding = new Padding(1, 0, 1, 0),
        };
        _console.Write(header);

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("[bold]Setting[/]")
            .AddColumn("[bold]Value[/]");

        table.AddRow("Kern Version", Markup.Escape(KernCliApp.GetVersion()));
        table.AddRow(".NET Runtime", Markup.Escape(RuntimeInformation.FrameworkDescription));
        table.AddRow(".NET SDK", Markup.Escape(sdkVersion));
        table.AddRow("OS & Architecture", Markup.Escape($"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})"));
        table.AddRow("Working Directory", Markup.Escape(workingDirectory));
        table.AddRow("Detected Project", Markup.Escape(projectLabel));
        table.AddRow("Rendering Mode", Markup.Escape(renderingMode));
        table.AddRow("Frontend", Markup.Escape(frontend));
        table.AddRow("PostgreSQL CLI", Markup.Escape(psqlStatus));
        table.AddRow("Timestamp", Markup.Escape(timestamp));

        _console.Write(table);
        return 0;
    }

    private static async Task<string> TryReadDotnetSdkVersionAsync(CancellationToken cancellationToken)
    {
        try
        {
            ProcessStartInfo startInfo = new("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("--version");

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return "Unavailable";
            }

            string output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output)
                ? output.Trim()
                : "Unavailable";
        }
        catch (Win32Exception)
        {
            return "Unavailable";
        }
    }

    private static string? FindExecutableOnPath(string name)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        string[] candidates = OperatingSystem.IsWindows()
            ? [$"{name}.exe", $"{name}.cmd", name]
            : [name];

        foreach (string directory in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string candidate in candidates)
            {
                string fullPath = Path.Combine(directory, candidate);
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
        }

        return null;
    }
}
