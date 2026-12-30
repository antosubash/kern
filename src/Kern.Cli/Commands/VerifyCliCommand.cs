using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Kern.Cli.Commands;

public sealed record ProcessCommandResult(int ExitCode, string StandardOutput, string StandardError);

public interface IProcessCommandRunner
{
    Task<ProcessCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken);
}

internal sealed class SystemProcessCommandRunner : IProcessCommandRunner
{
    public async Task<ProcessCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        try
        {
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return new ProcessCommandResult(1, string.Empty, $"Failed to start '{fileName}'.");
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);

            return new ProcessCommandResult(
                process.ExitCode,
                await stdoutTask,
                await stderrTask);
        }
        catch (Win32Exception ex)
        {
            return new ProcessCommandResult(127, string.Empty, $"Executable '{fileName}' not found: {ex.Message}");
        }
    }
}

public sealed class VerifyCliSettings : CommandSettings
{
    [CommandOption("-p|--project <PATH>")]
    [Description("Path to the Kern .csproj file (auto-discovered when omitted).")]
    public string? Project { get; init; }

    [CommandOption("--static-only")]
    [Description("Run only build/format/frontend static checks without running app verifiers.")]
    public bool StaticOnly { get; init; }

    [CommandOption("--app-only")]
    [Description("Skip static checks and run only the application's verify command.")]
    public bool AppOnly { get; init; }

    [CommandOption("-f|--feature <NAME>")]
    [Description("Filter app verifiers by feature (repeatable).")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1819:Properties should not return arrays",
        Justification = "Spectre.Console.Cli requires array properties for repeatable options.")]
    public string[] Features { get; init; } = [];

    [CommandOption("-c|--category <NAME>")]
    [Description("Filter app verifiers by category.")]
    public string? Category { get; init; }

    [CommandOption("--url <URL>")]
    [Description("Run app HTTP/browser verifiers against an already-running server.")]
    public string? BaseAddress { get; init; }

    [CommandOption("--no-browser")]
    [Description("Skip browser UI checks.")]
    public bool NoBrowser { get; init; }

    [CommandOption("--require-browser")]
    [Description("Fail instead of skipping if Playwright Chromium is unavailable.")]
    public bool RequireBrowser { get; init; }

    [CommandOption("--list")]
    [Description("List registered app verifiers without executing them.")]
    public bool ListOnly { get; init; }

    [CommandOption("--json")]
    [Description("Emit a unified structured JSON report (schemaVersion: 1).")]
    public bool JsonOutput { get; init; }
}

public sealed class VerifyCliCommand : AsyncCommand<VerifyCliSettings>
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly IAnsiConsole _console;
    private readonly TimeProvider _timeProvider;
    private readonly IProcessCommandRunner _processRunner;

    public VerifyCliCommand(
        IAnsiConsole console,
        TimeProvider timeProvider,
        IProcessCommandRunner? processRunner = null)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _console = console;
        _timeProvider = timeProvider;
        _processRunner = processRunner ?? new SystemProcessCommandRunner();
    }

    public override async Task<int> ExecuteAsync(
        CommandContext context,
        VerifyCliSettings settings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.StaticOnly && settings.AppOnly)
        {
            await WriteCliErrorAsync("Invalid Options", "Cannot combine --static-only and --app-only.", settings.JsonOutput, cancellationToken);
            return 2;
        }

        if (settings.StaticOnly && settings.ListOnly)
        {
            await WriteCliErrorAsync("Invalid Options", "Cannot combine --static-only and --list.", settings.JsonOutput, cancellationToken);
            return 2;
        }

        string workingDirectory = Directory.GetCurrentDirectory();
        ProjectDiscoveryResult discovery = ProjectLocator.FindProject(workingDirectory, settings.Project);
        if (discovery.ProjectPath is null)
        {
            await WriteCliErrorAsync(
                "Project Not Found",
                discovery.Error ?? "Could not locate a .csproj file.",
                settings.JsonOutput,
                cancellationToken);
            return 2;
        }

        string projectPath = discovery.ProjectPath;
        string projectDirectory = Path.GetDirectoryName(projectPath) ?? workingDirectory;
        long totalStart = _timeProvider.GetTimestamp();

        List<CliCheckStepResult> staticChecks = [];
        bool buildSucceeded = false;
        if (!settings.AppOnly && !settings.ListOnly)
        {
            buildSucceeded = await RunStaticChecksAsync(projectPath, projectDirectory, staticChecks, cancellationToken);
        }

        JsonElement? appReportJson = null;
        string? appRawOutput = null;
        int appExitCode = 0;

        bool shouldRunApp = !settings.StaticOnly && (settings.AppOnly || settings.ListOnly || buildSucceeded);
        if (shouldRunApp)
        {
            List<string> appArgs =
            [
                "run",
                "--no-launch-profile",
            ];

            if (buildSucceeded)
            {
                appArgs.Add("--no-build");
            }

            appArgs.Add("--project");
            appArgs.Add(projectPath);
            appArgs.Add("--");
            appArgs.Add("verify");

            foreach (string feature in settings.Features)
            {
                appArgs.Add("--feature");
                appArgs.Add(feature);
            }

            if (!string.IsNullOrWhiteSpace(settings.Category))
            {
                appArgs.Add("--category");
                appArgs.Add(settings.Category);
            }

            if (!string.IsNullOrWhiteSpace(settings.BaseAddress))
            {
                appArgs.Add("--url");
                appArgs.Add(settings.BaseAddress);
            }

            if (settings.NoBrowser)
            {
                appArgs.Add("--no-browser");
            }

            if (settings.RequireBrowser)
            {
                appArgs.Add("--require-browser");
            }

            if (settings.ListOnly)
            {
                appArgs.Add("--list");
            }

            if (settings.JsonOutput)
            {
                appArgs.Add("--json");
            }

            ProcessCommandResult appResult = await _processRunner.RunAsync(
                "dotnet",
                appArgs,
                projectDirectory,
                cancellationToken);

            appExitCode = appResult.ExitCode;
            appRawOutput = string.IsNullOrWhiteSpace(appResult.StandardOutput)
                ? appResult.StandardError
                : appResult.StandardOutput;

            bool installedVerify = false;
            if (appExitCode != 0 && IsVerifyCommandMissing(appRawOutput))
            {
                VerifyInstallResult installResult = await VerifyInstaller.EnsureInstalledAndWiredAsync(
                    projectPath,
                    projectDirectory,
                    _processRunner,
                    cancellationToken);

                if (installResult.Succeeded)
                {
                    installedVerify = installResult.PackageAdded || installResult.AppOptionsUpdated;
                    if (!appArgs.Contains("--no-build", StringComparer.Ordinal))
                    {
                        appArgs.Insert(2, "--no-build");
                    }

                    appResult = await _processRunner.RunAsync(
                        "dotnet",
                        appArgs,
                        projectDirectory,
                        cancellationToken);

                    appExitCode = appResult.ExitCode;
                    appRawOutput = string.IsNullOrWhiteSpace(appResult.StandardOutput)
                        ? appResult.StandardError
                        : appResult.StandardOutput;
                }
                else
                {
                    appRawOutput = installResult.ErrorMessage ?? _missingVerifyCommandGuidance;
                }
            }

            if (settings.JsonOutput && TryParseJsonElement(appResult.StandardOutput, out JsonElement parsed))
            {
                appReportJson = parsed;
            }

            if (installedVerify && !settings.JsonOutput)
            {
                _console.MarkupLine("[green]Installed Kern.Verify and registered KernVerifyPackage in Bootstrap/AppOptions.cs.[/]");
            }
        }

        bool staticPassed = staticChecks.All(static c => c.Passed);
        bool allPassed = staticPassed && appExitCode == 0;
        double durationMs = Math.Round(_timeProvider.GetElapsedTime(totalStart).TotalMilliseconds, 2);

        if (settings.JsonOutput)
        {
            var payload = new
            {
                schemaVersion = 1,
                passed = allPassed,
                timestampUtc = _timeProvider.GetUtcNow(),
                project = Path.GetFileName(projectPath),
                durationMs,
                staticChecks,
                appExitCode,
                appReport = appReportJson,
                appOutput = appReportJson is null ? appRawOutput : null,
            };

            await _console.Profile.Out.Writer.WriteLineAsync(
                JsonSerializer.Serialize(payload, _jsonOptions).AsMemory(),
                cancellationToken);
            return allPassed ? 0 : (appExitCode == 2 ? 2 : 1);
        }

        if (staticChecks.Count > 0)
        {
            RenderStaticTable(staticChecks);
        }

        if (!string.IsNullOrWhiteSpace(appRawOutput))
        {
            await _console.Profile.Out.Writer.WriteLineAsync(
                appRawOutput.TrimEnd().AsMemory(),
                cancellationToken);
        }

        return allPassed ? 0 : (appExitCode == 2 ? 2 : 1);
    }

    private const string _missingVerifyCommandGuidance =
        "This application does not have Kern.Verify registered. Run 'dotnet add package Kern.Verify' and register KernVerifyPackage in Bootstrap/AppOptions.cs, or run 'kern verify --static-only'.";

    private static bool IsVerifyCommandMissing(string? output) =>
        !string.IsNullOrWhiteSpace(output) &&
        output.Contains("Command 'verify' is not defined", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> RunStaticChecksAsync(
        string projectPath,
        string projectDirectory,
        List<CliCheckStepResult> results,
        CancellationToken cancellationToken)
    {
        CliCheckStepResult buildResult = await ExecuteCheckAsync(
            "dotnet:build",
            "dotnet",
            ["build", projectPath, "-warnaserror"],
            projectDirectory,
            cancellationToken);
        results.Add(buildResult);

        if (!buildResult.Passed)
        {
            return false;
        }

        results.Add(await ExecuteCheckAsync(
            "dotnet:format",
            "dotnet",
            ["format", projectPath, "--no-restore", "--verify-no-changes"],
            projectDirectory,
            cancellationToken));

        string packageJsonPath = Path.Combine(projectDirectory, "package.json");
        if (File.Exists(packageJsonPath))
        {
            HashSet<string> scripts = await ReadNpmScriptNamesAsync(packageJsonPath, cancellationToken);
            if (scripts.Contains("types:check"))
            {
                results.Add(await ExecuteCheckAsync(
                    "frontend:types",
                    "npm",
                    ["run", "--silent", "types:check"],
                    projectDirectory,
                    cancellationToken));
            }

            if (scripts.Contains("check"))
            {
                results.Add(await ExecuteCheckAsync(
                    "frontend:lint",
                    "npm",
                    ["run", "--silent", "check"],
                    projectDirectory,
                    cancellationToken));
            }
        }

        return true;
    }

    private async Task<CliCheckStepResult> ExecuteCheckAsync(
        string name,
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        long start = _timeProvider.GetTimestamp();
        ProcessCommandResult result = await _processRunner.RunAsync(fileName, arguments, workingDirectory, cancellationToken);
        double durationMs = Math.Round(_timeProvider.GetElapsedTime(start).TotalMilliseconds, 2);

        string message = result.ExitCode == 0
            ? "Passed"
            : ExtractFailureMessage(result.StandardError, result.StandardOutput) ?? $"Exited with code {result.ExitCode}.";

        return new CliCheckStepResult(name, result.ExitCode == 0, result.ExitCode, durationMs, message);
    }

    private async Task WriteCliErrorAsync(
        string title,
        string message,
        bool jsonOutput,
        CancellationToken cancellationToken)
    {
        if (jsonOutput)
        {
            string json = JsonSerializer.Serialize(
                new
                {
                    schemaVersion = 1,
                    passed = false,
                    timestampUtc = _timeProvider.GetUtcNow(),
                    error = message,
                },
                _jsonOptions);

            await _console.Profile.Out.Writer.WriteLineAsync(json.AsMemory(), cancellationToken);
            return;
        }

        ConsolePanels.WriteError(_console, title, message);
    }

    private void RenderStaticTable(IReadOnlyList<CliCheckStepResult> checks)
    {
        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold]Static & Build Checks[/]")
            .AddColumn("Status")
            .AddColumn("Check")
            .AddColumn("Time")
            .AddColumn("Message");

        foreach (CliCheckStepResult check in checks)
        {
            string badge = check.Passed ? "[green]PASS[/]" : "[bold red]FAIL[/]";
            string time = string.Format(CultureInfo.InvariantCulture, "{0:0.#} ms", check.DurationMs);
            table.AddRow(badge, Markup.Escape(check.Name), Markup.Escape(time), Markup.Escape(check.Message));
        }

        _console.Write(table);
    }

    private static async Task<HashSet<string>> ReadNpmScriptNamesAsync(
        string packageJsonPath,
        CancellationToken cancellationToken)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        try
        {
            string content = await File.ReadAllTextAsync(packageJsonPath, cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(content);
            if (doc.RootElement.TryGetProperty("scripts", out JsonElement scriptsElement)
                && scriptsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in scriptsElement.EnumerateObject())
                {
                    names.Add(property.Name);
                }
            }
        }
        catch (JsonException)
        {
            // Malformed package.json is ignored here; frontend tools will surface any error if invoked directly.
        }

        return names;
    }

    private static bool TryParseJsonElement(string raw, out JsonElement element)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            element = default;
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            element = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }

    private static string? ExtractFailureMessage(string stderr, string stdout)
    {
        string combined = string.IsNullOrWhiteSpace(stderr)
            ? stdout
            : string.IsNullOrWhiteSpace(stdout)
                ? stderr
                : $"{stderr}\n{stdout}";

        if (string.IsNullOrWhiteSpace(combined))
        {
            return null;
        }

        string[] lines = combined.Split('\n');

        // Prefer explicit compiler/analyzer error lines (e.g. "Program.cs(3,9): error CS0029: ...").
        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.Contains(": error ", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
        }

        // Otherwise return the first meaningful non-noise line.
        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0
                || trimmed.StartsWith("npm notice", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Determining projects to restore", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("All projects are up-to-date for restore", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Restored ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return trimmed;
        }

        return lines.Select(static l => l.Trim()).FirstOrDefault(static l => l.Length > 0);
    }

    private sealed record CliCheckStepResult(
        string Name,
        bool Passed,
        int ExitCode,
        double DurationMs,
        string Message);
}
