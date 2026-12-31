using System.Diagnostics;
using System.Globalization;
using Kern.Core.Settings;
using Kern.Data.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class SettingsBenchmarkTests
{
    private const int _warmupIterations = 200;
    private const int _measuredIterations = 10_000;

    private static readonly UserSettingKey<int> _benchPageSize = SettingKey.UserOrGlobal(
        defaultValue: 20,
        isPublic: true,
        key: "bench.page_size");

    [Fact]
    public async Task CachedSettingRead_IsFastAndLowOverhead()
    {
        ServiceCollection services = new();
        services.AddKernSettings(static options =>
        {
            options.CacheTtl = TimeSpan.FromMinutes(5);
            options.Register(_benchPageSize);
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernSettings settings = sp.GetRequiredService<IKernSettings>();
        CancellationToken ct = TestContext.Current.CancellationToken;

        SettingWriteResult saved = await settings.SetGlobalAsync(_benchPageSize, 50, cancellationToken: ct);
        Assert.True(saved.Succeeded);

        for (int i = 0; i < _warmupIterations; i++)
        {
            Assert.Equal(50, await settings.GetForUserAsync(_benchPageSize, "bench-user", ct));
        }

        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < _measuredIterations; i++)
        {
            Assert.Equal(50, await settings.GetForUserAsync(_benchPageSize, "bench-user", ct));
        }

        sw.Stop();
        double totalMs = Math.Max(sw.Elapsed.TotalMilliseconds, 0.001);
        double usPerOp = (totalMs * 1000.0) / _measuredIterations;
        double opsPerSec = _measuredIterations / Math.Max(sw.Elapsed.TotalSeconds, double.Epsilon);

        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Cached IKernSettings.GetForUserAsync: {_measuredIterations} reads in {totalMs:F2} ms ({usPerOp:F2} µs/op, {opsPerSec:F0} ops/s)"));

        Assert.True(totalMs < 5_000.0, $"Cached setting read unexpectedly slow: {totalMs:F2} ms for {_measuredIterations} ops.");
    }
}
