using System.Diagnostics;
using System.Globalization;
using Kern.Core.Features;
using Kern.Data.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FeatureManagement;

namespace Kern.Tests;

public sealed class FeatureFlagsBenchmarkTests
{
    private const int _warmupIterations = 200;
    private const int _measuredIterations = 10_000;

    [Fact]
    public async Task CachedFlagEvaluation_IsFastAndLowOverhead()
    {
        ServiceCollection services = new();
        services.AddKernFeatureFlags(static options =>
        {
            options.CacheTtl = TimeSpan.FromMinutes(5);
            options.DeclareFlag("bench.flag", defaultEnabled: true, defaultPercentage: 100);
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IFeatureManager manager = sp.GetRequiredService<IFeatureManager>();

        for (int i = 0; i < _warmupIterations; i++)
        {
            Assert.True(await manager.IsEnabledAsync("bench.flag"));
        }

        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < _measuredIterations; i++)
        {
            Assert.True(await manager.IsEnabledAsync("bench.flag"));
        }

        sw.Stop();
        double totalMs = Math.Max(sw.Elapsed.TotalMilliseconds, 0.001);
        double usPerOp = (totalMs * 1000.0) / _measuredIterations;
        double opsPerSec = _measuredIterations / Math.Max(sw.Elapsed.TotalSeconds, double.Epsilon);

        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Cached IFeatureManager.IsEnabledAsync: {_measuredIterations} evals in {totalMs:F2} ms ({usPerOp:F2} µs/op, {opsPerSec:F0} ops/s)"));

        Assert.True(totalMs < 5_000.0, $"Cached flag evaluation unexpectedly slow: {totalMs:F2} ms for {_measuredIterations} ops.");
    }
}
