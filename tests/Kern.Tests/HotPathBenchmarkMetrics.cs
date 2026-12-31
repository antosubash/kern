using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

internal static class HotPathBenchmarkMetrics
{
    public const string IterationsEnvVar = "KERN_BENCH_ITERATIONS";
    public const string PostgresUrlEnvVar = "KERN_TEST_POSTGRES_URL";
    public const string RedisUrlEnvVar = "KERN_TEST_REDIS_URL";
    public const int DefaultIterations = 300;

    public static readonly DateTimeOffset FixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    public static (int Warmup, int Iterations) GetCounts()
    {
        string? raw = Environment.GetEnvironmentVariable(IterationsEnvVar);
        int iterations = DefaultIterations;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out iterations) || iterations < 1)
            {
                throw new InvalidOperationException(
                    $"{IterationsEnvVar} must be a positive integer, got '{raw}'.");
            }
        }

        int warmup = Math.Min(100, Math.Max(20, iterations / 5));
        return (warmup, iterations);
    }

    public static string? GetPostgresConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable(PostgresUrlEnvVar);
        return string.IsNullOrWhiteSpace(configured) ? null : configured;
    }

    public static string? GetRedisConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable(RedisUrlEnvVar);
        return string.IsNullOrWhiteSpace(configured) ? null : configured;
    }

    public static string CreateRedisPrefix(string label) => $"bench-{label}-{Guid.NewGuid():N}";

    public static async Task<KernPostgresTestDatabase> CreatePostgresDatabaseAsync(
        string adminConnectionString,
        CancellationToken cancellationToken) =>
        await KernPostgresTestDatabase.CreateAsync(adminConnectionString, cancellationToken: cancellationToken);

    public static FakeTimeProvider CreateTimeProvider() => new(FixedNow);

    public static async Task<BenchmarkResult> MeasureAsync(
        string name,
        int warmup,
        int iterations,
        Func<int, ValueTask> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);

        for (int i = 0; i < warmup; i++)
        {
            await operation(i);
        }

        double[] samplesMs = new double[iterations];
        long totalStart = Stopwatch.GetTimestamp();

        for (int i = 0; i < iterations; i++)
        {
            long opStart = Stopwatch.GetTimestamp();
            await operation(warmup + i);
            samplesMs[i] = Stopwatch.GetElapsedTime(opStart).TotalMilliseconds;
        }

        TimeSpan totalElapsed = Stopwatch.GetElapsedTime(totalStart);
        Array.Sort(samplesMs);

        double totalMs = Math.Max(totalElapsed.TotalMilliseconds, 0.001);
        double rps = iterations / Math.Max(totalElapsed.TotalSeconds, double.Epsilon);
        double meanMs = samplesMs.Average();
        double p50Ms = Percentile(samplesMs, 0.50);
        double p95Ms = Percentile(samplesMs, 0.95);
        double p99Ms = Percentile(samplesMs, 0.99);

        return new BenchmarkResult(name, iterations, totalMs, rps, meanMs, p50Ms, p95Ms, p99Ms);
    }

    public static void WriteLine(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    public static void WriteResult(BenchmarkResult result) => WriteLine(result.Format());

    public static void WriteSkip(string name, string envVar) =>
        WriteLine($"[SKIP] {name}: {envVar} is not set.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Percentile(double[] sortedSamples, double quantile)
    {
        int index = (int)Math.Ceiling(quantile * sortedSamples.Length) - 1;
        index = Math.Clamp(index, 0, sortedSamples.Length - 1);
        return sortedSamples[index];
    }

    internal readonly record struct BenchmarkResult(
        string Name,
        int Iterations,
        double TotalMs,
        double Rps,
        double MeanMs,
        double P50Ms,
        double P95Ms,
        double P99Ms)
    {
        public string Format() =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"{Name}: {Iterations} ops in {TotalMs:F2} ms ({Rps:F0} RPS) | mean={MeanMs:F4} ms p50={P50Ms:F4} ms p95={P95Ms:F4} ms p99={P99Ms:F4} ms");
    }
}
