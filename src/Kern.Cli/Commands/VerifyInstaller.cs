using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Kern.Cli.Commands;

internal sealed record VerifyInstallResult(
    bool Succeeded,
    bool PackageAdded,
    bool AppOptionsUpdated,
    string? ErrorMessage);

/// <summary>
/// Automatically installs <c>Kern.Verify</c> and registers <c>KernVerifyPackage</c>
/// in <c>Bootstrap/AppOptions.cs</c> when <c>kern verify</c> runs against an app that
/// does not yet have verification configured.
/// </summary>
internal static partial class VerifyInstaller
{
    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [GeneratedRegex(@"^(?<indent>[ \t]*)return\s+(?<var>[A-Za-z_][A-Za-z0-9_]*)\s*;", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ReturnOptionsPattern();

    [GeneratedRegex(@"^(?<indent>[ \t]*)Routes\s*=", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex RoutesInitializerPattern();

    [GeneratedRegex(@"^(?<indent>[ \t]*)Packages\s*=\s*\r?\n?[ \t]*\{", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PackagesInitializerPattern();

    public static async Task<VerifyInstallResult> EnsureInstalledAndWiredAsync(
        string projectPath,
        string projectDirectory,
        IProcessCommandRunner processRunner,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        ArgumentNullException.ThrowIfNull(processRunner);

        bool packageAdded = false;
        (bool alreadyReferenced, string? targetVersion) = await InspectProjectReferenceAsync(projectPath, cancellationToken);

        if (!alreadyReferenced)
        {
            List<string> addArgs = ["add", projectPath, "package", "Kern.Verify"];
            if (!string.IsNullOrWhiteSpace(targetVersion))
            {
                addArgs.Add("--version");
                addArgs.Add(targetVersion);
            }

            ProcessCommandResult addResult = await processRunner.RunAsync(
                "dotnet",
                addArgs,
                projectDirectory,
                cancellationToken);

            if (addResult.ExitCode != 0)
            {
                string detail = FirstNonEmpty(addResult.StandardError, addResult.StandardOutput)
                    ?? $"dotnet add package Kern.Verify exited with code {addResult.ExitCode}.";
                return new VerifyInstallResult(false, false, false, $"Failed to install Kern.Verify: {detail}");
            }

            packageAdded = true;
        }

        string appOptionsPath = Path.Combine(projectDirectory, "Bootstrap", "AppOptions.cs");
        if (!File.Exists(appOptionsPath))
        {
            return new VerifyInstallResult(
                false,
                packageAdded,
                false,
                "Installed Kern.Verify, but could not find Bootstrap/AppOptions.cs to register KernVerifyPackage. Add 'options.Packages.Add(new KernVerifyPackage());' manually.");
        }

        string originalContent = await File.ReadAllTextAsync(appOptionsPath, cancellationToken);
        bool appOptionsUpdated = false;
        if (!originalContent.Contains("KernVerifyPackage", StringComparison.Ordinal))
        {
            if (!TryWireVerifyPackage(originalContent, out string updatedContent))
            {
                return new VerifyInstallResult(
                    false,
                    packageAdded,
                    false,
                    "Installed Kern.Verify, but could not automatically wire KernVerifyPackage in Bootstrap/AppOptions.cs. Add 'options.Packages.Add(new KernVerifyPackage());' manually.");
            }

            await File.WriteAllTextAsync(appOptionsPath, updatedContent, _utf8NoBom, cancellationToken);
            appOptionsUpdated = true;
        }

        ProcessCommandResult buildResult = await processRunner.RunAsync(
            "dotnet",
            ["build", projectPath, "-warnaserror"],
            projectDirectory,
            cancellationToken);

        if (buildResult.ExitCode != 0)
        {
            string detail = FirstNonEmpty(buildResult.StandardError, buildResult.StandardOutput)
                ?? $"dotnet build exited with code {buildResult.ExitCode}.";
            return new VerifyInstallResult(false, packageAdded, appOptionsUpdated, $"Failed to build after installing Kern.Verify: {detail}");
        }

        return new VerifyInstallResult(true, packageAdded, appOptionsUpdated, null);
    }

    internal static bool TryWireVerifyPackage(string source, out string updated)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (source.Contains("KernVerifyPackage", StringComparison.Ordinal))
        {
            updated = source;
            return true;
        }

        string lineEnding = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string withUsing = EnsureUsingDirective(source, "using Kern.Verify;", lineEnding);

        Match returnMatch = ReturnOptionsPattern().Match(withUsing);
        if (returnMatch.Success)
        {
            string indent = returnMatch.Groups["indent"].Value;
            string variable = returnMatch.Groups["var"].Value;
            string insertion = $"{indent}{variable}.Packages.Add(new KernVerifyPackage());{lineEnding}{lineEnding}";
            updated = withUsing.Insert(returnMatch.Index, insertion);
            return true;
        }

        Match packagesMatch = PackagesInitializerPattern().Match(withUsing);
        if (packagesMatch.Success)
        {
            string indent = packagesMatch.Groups["indent"].Value;
            int insertIndex = packagesMatch.Index + packagesMatch.Length;
            string insertion = $"{lineEnding}{indent}    new KernVerifyPackage(),";
            updated = withUsing.Insert(insertIndex, insertion);
            return true;
        }

        Match routesMatch = RoutesInitializerPattern().Match(withUsing);
        if (routesMatch.Success)
        {
            string indent = routesMatch.Groups["indent"].Value;
            string insertion =
                $"{indent}Packages ={lineEnding}" +
                $"{indent}{{{lineEnding}" +
                $"{indent}    new KernVerifyPackage(),{lineEnding}" +
                $"{indent}}},{lineEnding}";
            updated = withUsing.Insert(routesMatch.Index, insertion);
            return true;
        }

        updated = source;
        return false;
    }

    private static string EnsureUsingDirective(string source, string directive, string lineEnding)
    {
        if (source.Contains(directive, StringComparison.Ordinal))
        {
            return source;
        }

        string[] lines = source.Split(lineEnding);
        int insertIndex = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (!trimmed.StartsWith("using ", StringComparison.Ordinal))
            {
                break;
            }

            if (string.Compare(trimmed, directive, StringComparison.Ordinal) < 0)
            {
                insertIndex = i + 1;
            }
        }

        List<string> result = [.. lines];
        result.Insert(insertIndex, directive);
        return string.Join(lineEnding, result);
    }

    private static async Task<(bool AlreadyReferenced, string? TargetVersion)> InspectProjectReferenceAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(projectPath))
        {
            return (false, KernCliApp.GetPackageVersion());
        }

        string xml = await File.ReadAllTextAsync(projectPath, cancellationToken);
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return (false, KernCliApp.GetPackageVersion());
        }

        bool hasPackageRef = doc.Descendants("PackageReference")
            .Any(static e => string.Equals(e.Attribute("Include")?.Value, "Kern.Verify", StringComparison.OrdinalIgnoreCase));
        bool hasProjectRef = doc.Descendants("ProjectReference")
            .Any(static e => e.Attribute("Include")?.Value.Contains("Kern.Verify.csproj", StringComparison.OrdinalIgnoreCase) == true);

        if (hasPackageRef || hasProjectRef)
        {
            return (true, null);
        }

        XElement? kernCoreRef = doc.Descendants("PackageReference")
            .FirstOrDefault(static e => string.Equals(e.Attribute("Include")?.Value, "Kern.Core", StringComparison.OrdinalIgnoreCase));

        if (kernCoreRef is not null)
        {
            // When Kern.Core has no Version attribute (Central Package Management), omit --version.
            string? coreVersion = kernCoreRef.Attribute("Version")?.Value?.Trim();
            return (false, string.IsNullOrWhiteSpace(coreVersion) ? null : coreVersion);
        }

        return (false, KernCliApp.GetPackageVersion());
    }

    private static string? FirstNonEmpty(string? first, string? second)
    {
        if (!string.IsNullOrWhiteSpace(first))
        {
            return first.Trim();
        }

        return string.IsNullOrWhiteSpace(second) ? null : second.Trim();
    }
}
