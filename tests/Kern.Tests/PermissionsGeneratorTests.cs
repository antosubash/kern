using System.Collections.Immutable;
using System.ComponentModel;
using Kern.Core.Permissions;
using Kern.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Kern.Tests;

public sealed class PermissionsGeneratorTests
{
    private static readonly MetadataReference[] _metadataReferences = CreateMetadataReferences();

    [Fact]
    public void GeneratesStronglyTypedPermissionsRolesAndTypeScriptUnion()
    {
        const string source = """
            using System.ComponentModel;
            using Kern.Core.Permissions;

            namespace SampleApp.Authorization;

            [KernPermissions]
            public enum AppPermission
            {
                [Description("View tasks")]
                TasksRead,

                [Description("Create and edit tasks")]
                TasksWrite,

                [KernKey("settings.manage_all")]
                [Description("Manage global settings")]
                SettingsManage,
            }

            [KernRoles]
            public enum AppRole
            {
                Admin,
                [KernKey("Support-Agent")]
                SupportAgent,
            }
            """;

        (ImmutableArray<Diagnostic> generatorDiagnostics, ImmutableArray<Diagnostic> compileDiagnostics, IReadOnlyDictionary<string, string> generated) =
            RunGenerator(source);

        Assert.Empty(generatorDiagnostics);
        Assert.Empty(compileDiagnostics);

        string permsCode = Assert.Contains("SampleApp_Authorization_AppPermission.g.cs", generated);
        Assert.Contains("public static class AppPermissions", permsCode, StringComparison.Ordinal);
        Assert.Contains("KernPermission TasksRead = new(\"tasks.read\");", permsCode, StringComparison.Ordinal);
        Assert.Contains("KernPermission TasksWrite = new(\"tasks.write\");", permsCode, StringComparison.Ordinal);
        Assert.Contains("KernPermission SettingsManage = new(\"settings.manage_all\");", permsCode, StringComparison.Ordinal);
        Assert.Contains("\"View tasks\"", permsCode, StringComparison.Ordinal);
        Assert.Contains("ToKernPermission(this AppPermission permission)", permsCode, StringComparison.Ordinal);

        string rolesCode = Assert.Contains("SampleApp_Authorization_AppRole.g.cs", generated);
        Assert.Contains("public static class AppRoles", rolesCode, StringComparison.Ordinal);
        Assert.Contains("KernRole Admin = new(\"Admin\");", rolesCode, StringComparison.Ordinal);
        Assert.Contains("KernRole SupportAgent = new(\"Support-Agent\");", rolesCode, StringComparison.Ordinal);
        Assert.Contains("ToKernRole(this AppRole role)", rolesCode, StringComparison.Ordinal);

        string tsCode = Assert.Contains("KernGeneratedTypeScriptPermissions.g.cs", generated);
        Assert.Contains("export type AppPermission = \\\"tasks.read\\\" | \\\"tasks.write\\\" | \\\"settings.manage_all\\\";", tsCode, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsKern003_ForEmptyEnumInvalidKeyCollisionAndBadClassName()
    {
        const string source = """
            using Kern.Core.Permissions;

            namespace SampleApp;

            [KernPermissions]
            public enum EmptyPermission
            {
            }

            [KernPermissions]
            public enum BadPermission
            {
                [KernKey("Tasks.*")]
                Wildcard,
                [KernKey("tasks.read")]
                First,
                [KernKey("tasks.read")]
                Second,
            }

            [KernRoles(GeneratedClassName = "BadRole")]
            public enum BadRole
            {
                Admin,
            }
            """;

        (ImmutableArray<Diagnostic> generatorDiagnostics, _, _) = RunGenerator(source);

        Assert.Equal(4, generatorDiagnostics.Length);
        Assert.All(generatorDiagnostics, static d => Assert.Equal("KERN003", d.Id));
        Assert.Contains(generatorDiagnostics, static d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("at least one member", StringComparison.Ordinal));
        Assert.Contains(generatorDiagnostics, static d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("invalid key", StringComparison.Ordinal));
        Assert.Contains(generatorDiagnostics, static d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("duplicate key", StringComparison.Ordinal));
        Assert.Contains(generatorDiagnostics, static d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("GeneratedClassName", StringComparison.Ordinal));
    }

    private static (
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        ImmutableArray<Diagnostic> CompileDiagnostics,
        IReadOnlyDictionary<string, string> GeneratedSources) RunGenerator(string source)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source);
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "PermissionsGeneratorTestAssembly",
            syntaxTrees: [syntaxTree],
            references: _metadataReferences,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        KernPermissionsGenerator generator = new();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation outputCompilation, out ImmutableArray<Diagnostic> generatorDiagnostics);

        GeneratorDriverRunResult runResult = driver.GetRunResult();
        Dictionary<string, string> generated = new(StringComparer.Ordinal);
        foreach (GeneratedSourceResult result in runResult.Results[0].GeneratedSources)
        {
            generated[result.HintName] = result.SourceText.ToString();
        }

        ImmutableArray<Diagnostic> compileErrors = [.. outputCompilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error)];
        return (generatorDiagnostics, compileErrors, generated);
    }

    private static MetadataReference[] CreateMetadataReferences()
    {
        string trustedAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        List<MetadataReference> references = [.. trustedAssemblies
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))];

        references.Add(MetadataReference.CreateFromFile(typeof(KernPermission).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(DescriptionAttribute).Assembly.Location));
        return [.. references];
    }
}
