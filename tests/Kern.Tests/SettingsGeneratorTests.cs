using System.Collections.Immutable;
using System.Globalization;
using Kern.Core.Settings;
using Kern.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Kern.Tests;

public sealed class SettingsGeneratorTests
{
    private static readonly MetadataReference[] _metadataReferences = CreateMetadataReferences();

    [Fact]
    public void GeneratesAllRegistryAndTypeScriptInterfaceForPublicSettingsOnly()
    {
        const string source = """
            using Kern.Core.Settings;

            namespace SampleApp.Configuration;

            [KernSettings]
            public static partial class AppSettings
            {
                public static readonly GlobalSettingKey<string> SiteName = SettingKey.Global(
                    defaultValue: "Kern",
                    isPublic: true);

                public static readonly UserSettingKey<int> DefaultPageSize = SettingKey.UserOrGlobal(
                    defaultValue: 20,
                    isPublic: true);

                public static readonly GlobalSettingKey<bool> InternalFlag = SettingKey.Global(
                    defaultValue: false,
                    isPublic: false);

                public static readonly GlobalSecretSettingKey WebhookToken = SettingKey.GlobalSecret();
            }
            """;

        (ImmutableArray<Diagnostic> generatorDiagnostics, ImmutableArray<Diagnostic> compileDiagnostics, IReadOnlyDictionary<string, string> generated) =
            RunGenerator(source);

        Assert.Empty(generatorDiagnostics);
        Assert.Empty(compileDiagnostics);

        string partialCode = Assert.Contains("SampleApp_Configuration_AppSettings.Settings.g.cs", generated);
        Assert.Contains("public static partial class AppSettings", partialCode, StringComparison.Ordinal);
        Assert.Contains("SiteName,", partialCode, StringComparison.Ordinal);
        Assert.Contains("DefaultPageSize,", partialCode, StringComparison.Ordinal);
        Assert.Contains("InternalFlag,", partialCode, StringComparison.Ordinal);
        Assert.Contains("WebhookToken,", partialCode, StringComparison.Ordinal);

        string tsCode = Assert.Contains("KernGeneratedTypeScriptSettings.g.cs", generated);
        Assert.Contains("export interface AppSettingsPublic", tsCode, StringComparison.Ordinal);
        Assert.Contains("\\\"site.name\\\": string;", tsCode, StringComparison.Ordinal);
        Assert.Contains("\\\"default.page.size\\\": number;", tsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("internal.flag", tsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("webhook.token", tsCode, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsKern004_ForNonPartialEmptyOrUnsupportedPublicType()
    {
        const string source = """
            using Kern.Core.Settings;

            namespace SampleApp;

            public sealed class UnmappableType { }

            [KernSettings]
            public static class NotPartialSettings
            {
                public static readonly GlobalSettingKey<string> Name = SettingKey.Global("x");
            }

            [KernSettings]
            public static partial class EmptySettings
            {
            }

            [KernSettings]
            public static partial class BadPublicSettings
            {
                public static readonly GlobalSettingKey<UnmappableType> Bad = SettingKey.Global(
                    new UnmappableType(),
                    isPublic: true);
            }
            """;

        (ImmutableArray<Diagnostic> generatorDiagnostics, _, _) = RunGenerator(source);

        Assert.Equal(3, generatorDiagnostics.Length);
        Assert.All(generatorDiagnostics, static d => Assert.Equal("KERN004", d.Id));
        Assert.Contains(generatorDiagnostics, static d => d.GetMessage(CultureInfo.InvariantCulture).Contains("partial", StringComparison.Ordinal));
        Assert.Contains(generatorDiagnostics, static d => d.GetMessage(CultureInfo.InvariantCulture).Contains("at least one", StringComparison.Ordinal));
        Assert.Contains(generatorDiagnostics, static d => d.GetMessage(CultureInfo.InvariantCulture).Contains("unsupported TypeScript type", StringComparison.Ordinal));
    }

    private static (
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        ImmutableArray<Diagnostic> CompileDiagnostics,
        IReadOnlyDictionary<string, string> GeneratedSources) RunGenerator(string source)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source);
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "SettingsGeneratorTestAssembly",
            syntaxTrees: [syntaxTree],
            references: _metadataReferences,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        KernSettingsGenerator generator = new();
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

        references.Add(MetadataReference.CreateFromFile(typeof(ISettingKey).Assembly.Location));
        return [.. references];
    }
}
