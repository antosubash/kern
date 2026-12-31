using System.Collections.Immutable;
using Kern.Core;
using Kern.Core.Routing;
using Kern.Generators;
using Kern.Playground.Routes;
using Microsoft.AspNetCore.Builder;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Kern.Tests;

public sealed class RoutesGeneratorTests
{
    [Fact]
    public void GeneratesTypedCSharpBuildersAndStrictTypeScriptHelpers()
    {
        const string source = """
            using Kern.Core.Routing;

            namespace SampleApp;

            [KernRoutes]
            [KernRoute("tasks.index", "/tasks", "GET")]
            [KernRoute("api.tasks.show", "/api/tasks/{id:int}", "GET")]
            [KernRoute("api.tasks.tag", "/api/tasks/{id:long}/tags/{slug}", "POST")]
            [KernRoute("api.runs.get", "/api/runs/{runId:guid}/{verbose:bool}", "DELETE")]
            public static partial class SampleRoutes;
            """;

        (ImmutableArray<Diagnostic> diagnostics, IReadOnlyList<string> generatedSources) = RunRoutesGenerator(source);

        Assert.Empty(diagnostics);
        string csRouteClass = Assert.Single(generatedSources, s => s.Contains("partial class SampleRoutes", StringComparison.Ordinal));
        string tsHolder = Assert.Single(generatedSources, s => s.Contains("KernGeneratedTypeScriptRoutes", StringComparison.Ordinal));

        Assert.Contains("public const string ApiTasksShowPattern = \"/api/tasks/{id:int}\";", csRouteClass, StringComparison.Ordinal);
        Assert.Contains("public static string ApiTasksShow(int id)", csRouteClass, StringComparison.Ordinal);
        Assert.Contains("global::System.Uri.EscapeDataString(slug)", csRouteClass, StringComparison.Ordinal);
        Assert.Contains("runId.ToString(\"D\")", csRouteClass, StringComparison.Ordinal);
        Assert.Contains("(verbose ? \"true\" : \"false\")", csRouteClass, StringComparison.Ordinal);

        Assert.Contains("apiTasksShow: (id: number): KernRouteCall<\\\"get\\\">", tsHolder, StringComparison.Ordinal);
        Assert.Contains("encodeURIComponent(slug)", tsHolder, StringComparison.Ordinal);
        Assert.Contains("apiRunsGet: (runId: string, verbose: boolean): KernRouteCall<\\\"delete\\\">", tsHolder, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[KernRoutes] public static class NotPartial;", "partial")]
    [InlineData("[KernRoutes][KernRoute(\"a\", \"/a\", \"GET\")][KernRoute(\"a\", \"/b\", \"GET\")] public static partial class Dup;", "Duplicate route name")]
    [InlineData("[KernRoutes][KernRoute(\"bad.method\", \"/a\", \"BREW\")] public static partial class BadMethod;", "unsupported HTTP method")]
    [InlineData("[KernRoutes][KernRoute(\"bad.path\", \"no-slash\", \"GET\")] public static partial class BadPath;", "must start with '/'")]
    [InlineData("[KernRoutes][KernRoute(\"bad.brace\", \"/tasks/{id\", \"GET\")] public static partial class BadBrace;", "unclosed")]
    [InlineData("[KernRoutes][KernRoute(\"bad.constraint\", \"/tasks/{id:regex(abc)}\", \"GET\")] public static partial class BadConstraint;", "unsupported constraint")]
    [InlineData("[KernRoutes][KernRoute(\"dup.param\", \"/tasks/{id:int}/{id:int}\", \"GET\")] public static partial class DupParam;", "duplicate parameter")]
    public void EmitsKern005ForInvalidRouteDeclarations(string declaration, string expectedMessageFragment)
    {
        string source = $"""
            using Kern.Core.Routing;

            namespace SampleApp;

            {declaration}
            """;

        (ImmutableArray<Diagnostic> diagnostics, _) = RunRoutesGenerator(source);

        Diagnostic diag = Assert.Single(diagnostics, d => d.Id == "KERN005");
        Assert.Equal(DiagnosticSeverity.Error, diag.Severity);
        Assert.Contains(expectedMessageFragment, diag.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StartupValidator_FailsWhenDeclaredRouteIsUnmappedOrMethodMismatches()
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            Routes =
            {
                Web = static routes =>
                {
                    routes.MapGet("/tasks", static () => "ok");
                },
            },
        };
        options.Routes.DeclareRoutes(
        [
            new KernDeclaredRoute("tasks.index", "GET", "/tasks"),
            new KernDeclaredRoute("tasks.missing", "POST", "/tasks/missing"),
            new KernDeclaredRoute("tasks.wrong-method", "DELETE", "/tasks"),
        ]);

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.Equal(2, ex.Errors.Count);
        Assert.Contains(ex.Errors, e => e.Contains("tasks.missing", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, e => e.Contains("tasks.wrong-method", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartupValidator_PassesWhenAllDeclaredRoutesAreMapped()
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            Routes =
            {
                Api = static routes =>
                {
                    routes.MapPatch("/tasks/{id:int}", static (int id) => id);
                },
            },
        };
        options.Routes.DeclareRoutes(
        [
            new KernDeclaredRoute("api.tasks.patch", "PATCH", "/api/tasks/{id:int}"),
        ]);

        await using WebApplication app = KernApp.Build([], options);
        Assert.NotNull(app);
    }

    [Fact]
    public void PlaygroundAppRoutes_BuildsExpectedUrls()
    {
        Assert.Equal("/", AppRoutes.Home());
        Assert.Equal("/tasks", AppRoutes.TasksIndex());
        Assert.Equal("/api/tasks/42", AppRoutes.ApiTasksPatch(42));
        Assert.Equal("/api/tasks/99", AppRoutes.ApiTasksDelete(99));
        Assert.Equal("/api/tasks/{id:int}", AppRoutes.ApiTasksPatchPattern);
        Assert.True(AppRoutes.All.Count >= 9);
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, IReadOnlyList<string> Sources) RunRoutesGenerator(string source)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source);
        List<MetadataReference> references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(KernRoutesAttribute).Assembly.Location),
        ];

        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string systemRuntimePath = Path.Combine(runtimeDir, "System.Runtime.dll");
        if (File.Exists(systemRuntimePath))
        {
            references.Add(MetadataReference.CreateFromFile(systemRuntimePath));
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            "RoutesGeneratorTestAssembly",
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        KernRoutesGenerator generator = new();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diagnostics);

        GeneratorDriverRunResult runResult = driver.GetRunResult();
        List<string> generated = [.. runResult.GeneratedTrees.Select(static t => t.GetText().ToString())];
        return (diagnostics, generated);
    }
}
