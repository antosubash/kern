using System.ComponentModel;
using System.Diagnostics;
using Spectre.Console;

namespace Kern.Cli.Commands;

/// <summary>
/// Forwards unrecognized non-flag subcommands (such as <c>route:list</c>) to the app via <c>dotnet run</c>.
/// </summary>
public static class PassthroughRunner
{
    /// <summary>
    /// Executes an app-provided command against the current directory's <c>.csproj</c>.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        IAnsiConsole console,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(console);

        if (args.Length == 0)
        {
            ConsolePanels.WriteError(console, "Invalid command", "No command was provided.");
            return 1;
        }

        // Refuse unknown top-level flags instead of forwarding them to dotnet run.
        if (args[0].Length > 0 && args[0][0] == '-')
        {
            ConsolePanels.WriteError(
                console,
                "Unknown option",
                $"Unknown option '{args[0]}'. Run 'kern --help' to see available commands and options.");
            return 1;
        }

        string currentDirectory = Directory.GetCurrentDirectory();
        ProjectDiscoveryResult discovery = ProjectLocator.FindProject(currentDirectory);
        if (discovery.ProjectPath is null)
        {
            ConsolePanels.WriteError(
                console,
                "Cannot run app command",
                discovery.Error ?? $"Unable to locate a .csproj file to run '{args[0]}'.");
            return 1;
        }

        ProcessStartInfo startInfo = new("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(discovery.ProjectPath) ?? currentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--project");
        startInfo.ArgumentList.Add(discovery.ProjectPath);
        startInfo.ArgumentList.Add("--");
        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        try
        {
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                ConsolePanels.WriteError(console, "Execution failed", "Failed to start 'dotnet run'.");
                return 1;
            }

            Task stdoutTask = ForwardPlainAsync(process.StandardOutput, console, cancellationToken);
            Task stderrTask = ForwardPlainAsync(process.StandardError, console, cancellationToken);

            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Win32Exception ex)
        {
            ConsolePanels.WriteError(console, "Execution failed", $"Unable to launch dotnet CLI: {ex.Message}");
            return 1;
        }
    }

    private static async Task ForwardPlainAsync(
        StreamReader reader,
        IAnsiConsole console,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            console.WriteLine(line);
        }
    }
}
