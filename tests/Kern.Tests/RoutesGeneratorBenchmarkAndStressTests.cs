using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Kern.Core.Routing;
using Kern.Generators;
using Kern.Playground.Routes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Kern.Tests;

public sealed class RoutesGeneratorBenchmarkAndStressTests
{
    [Fact]
    public void GeneratedRouteBuilders_ThroughputBenchmark()
    {
        const int warmupIterations = 10_000;
        const int measuredIterations = 100_000;

        Func<string, string, int, bool, string> escapedBuilder = CompileGeneratedSlugBuilder();

        for (int i = 0; i < warmupIterations; i++)
        {
            _ = AppRoutes.Home();
            _ = AppRoutes.TasksIndex();
            _ = AppRoutes.ApiTasksPatch(i);
            _ = escapedBuilder("tools & kits", "hello world/v1?x=1#frag", i, (i & 1) == 0);
        }

        // Static route builder
        int totalLen = 0;
        long startStatic = Stopwatch.GetTimestamp();
        for (int i = 0; i < measuredIterations; i++)
        {
            totalLen += AppRoutes.TasksIndex().Length;
        }

        TimeSpan elapsedStatic = Stopwatch.GetElapsedTime(startStatic);

        // Numeric route builder
        long startInt = Stopwatch.GetTimestamp();
        for (int i = 0; i < measuredIterations; i++)
        {
            totalLen += AppRoutes.ApiTasksPatch(i).Length;
        }

        TimeSpan elapsedInt = Stopwatch.GetElapsedTime(startInt);

        // Generated escaped multi-param route builder
        long startEscaped = Stopwatch.GetTimestamp();
        for (int i = 0; i < measuredIterations; i++)
        {
            totalLen += escapedBuilder("tools & kits", "hello world/v1?x=1#frag", i, (i & 1) == 0).Length;
        }

        TimeSpan elapsedEscaped = Stopwatch.GetElapsedTime(startEscaped);

        Assert.True(totalLen > 0);
        WriteBuilderMetric("AppRoutes.TasksIndex() [static]", measuredIterations, elapsedStatic);
        WriteBuilderMetric("AppRoutes.ApiTasksPatch(int)", measuredIterations, elapsedInt);
        WriteBuilderMetric("Generated StressSlug(string,string,int,bool)", measuredIterations, elapsedEscaped);
    }

    [Fact]
    public async Task KernRoutesGenerator_ScaleDeterminismAndConcurrentBuilderStress()
    {
        const int routeCount = 250;
        const int concurrentGeneratorPasses = 8;
        const int builderThreads = 16;
        const int builderIterationsPerThread = 2_000;
        CancellationToken ct = TestContext.Current.CancellationToken;

        StringBuilder sourceBuilder = new();
        sourceBuilder.AppendLine("using Kern.Core.Routing;");
        sourceBuilder.AppendLine("namespace ScaleApp;");
        sourceBuilder.AppendLine("[KernRoutes]");

        string[] methods = ["GET", "POST", "PUT", "PATCH", "DELETE"];
        for (int i = 0; i < routeCount; i++)
        {
            string method = methods[i % methods.Length];
            string template = (i % 6) switch
            {
                0 => $"/api/r{i}/{{id:int}}",
                1 => $"/api/r{i}/{{id:long}}/items/{{code:alpha}}",
                2 => $"/api/r{i}/{{runId:guid}}",
                3 => $"/api/r{i}/{{enabled:bool}}/toggle",
                4 => $"/api/r{i}/search/{{query}}",
                _ => $"/api/r{i}/static",
            };
            sourceBuilder.AppendLine(CultureInfo.InvariantCulture, $"[KernRoute(\"api.r{i}.op\", \"{template}\", \"{method}\")]");
        }

        sourceBuilder.AppendLine("public static partial class ScaleRoutes;");
        string source = sourceBuilder.ToString();

        CSharpCompilation compilation = CreateCompilation(source);

        long genStart = Stopwatch.GetTimestamp();
        Task<(ImmutableArray<Diagnostic> Diagnostics, string CsContent, string TsContent)>[] genTasks =
            new Task<(ImmutableArray<Diagnostic>, string, string)>[concurrentGeneratorPasses];

        for (int p = 0; p < concurrentGeneratorPasses; p++)
        {
            genTasks[p] = Task.Run(() =>
            {
                GeneratorDriver driver = CSharpGeneratorDriver.Create(new KernRoutesGenerator());
                driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diagnostics);
                GeneratorDriverRunResult result = driver.GetRunResult();

                string cs = result.GeneratedTrees
                    .Select(static t => t.GetText().ToString())
                    .Single(static text => text.Contains("partial class ScaleRoutes", StringComparison.Ordinal));
                string ts = result.GeneratedTrees
                    .Select(static t => t.GetText().ToString())
                    .Single(static text => text.Contains("KernGeneratedTypeScriptRoutes", StringComparison.Ordinal));

                return (diagnostics, cs, ts);
            }, ct);
        }

        (ImmutableArray<Diagnostic> Diagnostics, string CsContent, string TsContent)[] genResults = await Task.WhenAll(genTasks);
        TimeSpan genElapsed = Stopwatch.GetElapsedTime(genStart);

        string baselineCs = genResults[0].CsContent;
        string baselineTs = genResults[0].TsContent;

        foreach ((ImmutableArray<Diagnostic> diagnostics, string cs, string ts) in genResults)
        {
            Assert.Empty(diagnostics);
            Assert.Equal(baselineCs, cs);
            Assert.Equal(baselineTs, ts);
        }

        for (int i = 0; i < routeCount; i++)
        {
            Assert.Contains($"public static string ApiR{i}Op(", baselineCs, StringComparison.Ordinal);
            Assert.Contains($"apiR{i}Op:", baselineTs, StringComparison.Ordinal);
        }

        // Concurrent adversarial URL-escaping stress test (16 x 2,000 = 32,000 invocations).
        Func<string, string, int, bool, string> escapedBuilder = CompileGeneratedSlugBuilder();
        string[] adversarialInputs =
        [
            "simple-slug",
            "hello world/sub?a=1&b=2#hash",
            "../../etc/passwd",
            "café naïve 🚀 日本語",
            "100%+encoded=true;next",
        ];

        long builderStart = Stopwatch.GetTimestamp();
        Task[] builderTasks = new Task[builderThreads];
        for (int t = 0; t < builderThreads; t++)
        {
            int threadId = t;
            builderTasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < builderIterationsPerThread; i++)
                {
                    string cat = adversarialInputs[(threadId + i) % adversarialInputs.Length];
                    string slug = adversarialInputs[(threadId + i + 2) % adversarialInputs.Length];
                    bool active = ((threadId + i) & 1) == 0;

                    string url = escapedBuilder(cat, slug, i, active);
                    string expected = string.Create(
                        CultureInfo.InvariantCulture,
                        $"/items/{Uri.EscapeDataString(cat)}/{Uri.EscapeDataString(slug)}/v/{i}/active/{(active ? "true" : "false")}");

                    Assert.Equal(expected, url);
                }
            }, ct);
        }

        await Task.WhenAll(builderTasks);
        TimeSpan builderElapsed = Stopwatch.GetElapsedTime(builderStart);
        int totalCalls = builderThreads * builderIterationsPerThread;

        HotPathBenchmarkMetrics.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"KernRoutesGenerator stress: {routeCount} routes x {concurrentGeneratorPasses} concurrent passes in {genElapsed.TotalMilliseconds:F2} ms (0 diagnostics, byte-identical) | builder stress: {totalCalls} parallel calls in {builderElapsed.TotalMilliseconds:F2} ms ({totalCalls / Math.Max(builderElapsed.TotalSeconds, double.Epsilon):F0} ops/s)"));
    }

    private static Func<string, string, int, bool, string> CompileGeneratedSlugBuilder()
    {
        const string source = """
            using Kern.Core.Routing;

            namespace GeneratedStress;

            [KernRoutes]
            [KernRoute("stress.slug", "/items/{category}/{slug}/v/{version:int}/active/{active:bool}", "GET")]
            public static partial class StressRoutes;
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new KernRoutesGenerator());
        _ = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out ImmutableArray<Diagnostic> genDiagnostics);
        Assert.Empty(genDiagnostics);

        using MemoryStream ms = new();
        Microsoft.CodeAnalysis.Emit.EmitResult emit = updated.Emit(ms);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Select(static d => d.ToString())));

        ms.Position = 0;
        AssemblyLoadContext alc = new("RoutesStressLoad", isCollectible: true);
        Assembly assembly = alc.LoadFromStream(ms);
        Type type = assembly.GetType("GeneratedStress.StressRoutes", throwOnError: true)!;
        MethodInfo method = type.GetMethod("StressSlug", BindingFlags.Public | BindingFlags.Static)!;
        return method.CreateDelegate<Func<string, string, int, bool, string>>();
    }

    private static void WriteBuilderMetric(string name, int iterations, TimeSpan elapsed)
    {
        double totalMs = Math.Max(elapsed.TotalMilliseconds, 0.0001);
        double opsPerSec = iterations / Math.Max(elapsed.TotalSeconds, double.Epsilon);
        double nsPerOp = elapsed.TotalNanoseconds / iterations;
        HotPathBenchmarkMetrics.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{name}: {iterations} ops in {totalMs:F2} ms ({opsPerSec:F0} ops/s | {nsPerOp:F1} ns/op)"));
    }

    private static CSharpCompilation CreateCompilation(string source)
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

        string collectionsPath = Path.Combine(runtimeDir, "System.Collections.dll");
        if (File.Exists(collectionsPath))
        {
            references.Add(MetadataReference.CreateFromFile(collectionsPath));
        }

        string uriPath = Path.Combine(runtimeDir, "System.Private.Uri.dll");
        if (File.Exists(uriPath))
        {
            references.Add(MetadataReference.CreateFromFile(uriPath));
        }

        return CSharpCompilation.Create(
            $"RoutesGeneratorStress_{Guid.NewGuid():N}",
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
