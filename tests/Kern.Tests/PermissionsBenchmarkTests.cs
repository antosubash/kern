using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Kern.Core.Permissions;
using Kern.Data.Permissions;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class PermissionsBenchmarkTests
{
    private const int _warmupIterations = 200;
    private const int _measuredIterations = 10_000;

    private static readonly KernPermission _benchPerm = new("bench.read");
    private static readonly KernRole _benchRole = new("BenchRole");

    [Fact]
    public async Task CachedPermissionEvaluation_IsFastAndLowOverhead()
    {
        ServiceCollection services = new();
        services.AddKernPermissions(static options =>
        {
            options.CacheTtl = TimeSpan.FromMinutes(5);
            options.Register(new KernPermissionDescriptor(_benchPerm, "Benchmark permission"));
            options.DeclareRole(_benchRole, static role => role.Grant(_benchPerm));
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernPermissionManager manager = sp.GetRequiredService<IKernPermissionManager>();
        IKernPermissionEvaluator evaluator = sp.GetRequiredService<IKernPermissionEvaluator>();
        CancellationToken ct = TestContext.Current.CancellationToken;

        await manager.SyncDeclaredRolesAsync(ct);
        Assert.True(await manager.AssignRoleAsync("bench-user", _benchRole, ct));

        ClaimsPrincipal user = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "bench-user")], "Bench"));

        for (int i = 0; i < _warmupIterations; i++)
        {
            Assert.True(await evaluator.HasAsync(user, _benchPerm, ct));
        }

        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < _measuredIterations; i++)
        {
            Assert.True(await evaluator.HasAsync(user, _benchPerm, ct));
        }

        sw.Stop();
        double totalMs = Math.Max(sw.Elapsed.TotalMilliseconds, 0.001);
        double usPerOp = (totalMs * 1000.0) / _measuredIterations;
        double opsPerSec = _measuredIterations / Math.Max(sw.Elapsed.TotalSeconds, double.Epsilon);

        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Cached IKernPermissionEvaluator.HasAsync: {_measuredIterations} evals in {totalMs:F2} ms ({usPerOp:F2} µs/op, {opsPerSec:F0} ops/s)"));

        Assert.True(totalMs < 5_000.0, $"Cached permission evaluation unexpectedly slow: {totalMs:F2} ms for {_measuredIterations} ops.");
    }
}
