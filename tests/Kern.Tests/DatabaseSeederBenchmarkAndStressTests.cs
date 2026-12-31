using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Kern.Data.Seeding;
using Kern.Data.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Kern.Tests;

public sealed class DatabaseSeederBenchmarkAndStressTests
{
    private const int _seedRowCount = 50;

    [Fact]
    public async Task SeederRunner_ThroughputAndIdempotencyBenchmark()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        // InMemory idempotent seeder benchmark.
        ConcurrentDictionary<string, string> inMemoryTable = new(StringComparer.Ordinal);
        ServiceCollection memServices = new();
        memServices.AddSingleton(inMemoryTable);
        memServices.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development));
        memServices.AddKernSeeders(static opt => opt.AddSeeder<InMemoryIdempotentSeeder>());

        await using (ServiceProvider sp = memServices.BuildServiceProvider())
        {
            IKernSeederRunner runner = sp.GetRequiredService<IKernSeederRunner>();
            HotPathBenchmarkMetrics.BenchmarkResult memResult = await HotPathBenchmarkMetrics.MeasureAsync(
                "Seeder Run [InMemory, idempotent 50 rows]",
                warmup,
                iterations,
                async _ =>
                {
                    KernSeederResult result = await runner.RunAsync("bench.inmemory", cancellationToken: ct);
                    Assert.Single(result.Executions);
                    Assert.True(result.Executions[0].Executed);
                });

            Assert.Equal(_seedRowCount, inMemoryTable.Count);
            HotPathBenchmarkMetrics.WriteResult(memResult);
        }

        // PostgreSQL idempotent seeder benchmark.
        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await EnsureSeedTableAsync(database.ConnectionString, ct);

            ServiceCollection pgServices = new();
            pgServices.AddSingleton(new SeedDbConfig(database.ConnectionString));
            pgServices.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development));
            pgServices.AddKernSeeders(static opt => opt.AddSeeder<PostgresIdempotentSeeder>());

            await using ServiceProvider sp = pgServices.BuildServiceProvider();
            IKernSeederRunner runner = sp.GetRequiredService<IKernSeederRunner>();

            long initialStart = Stopwatch.GetTimestamp();
            _ = await runner.RunAsync("bench.postgres", cancellationToken: ct);
            TimeSpan initialElapsed = Stopwatch.GetElapsedTime(initialStart);

            HotPathBenchmarkMetrics.BenchmarkResult pgResult = await HotPathBenchmarkMetrics.MeasureAsync(
                "Seeder Re-run [PostgreSQL, idempotent 50 rows]",
                Math.Min(warmup, 20),
                Math.Min(iterations, 100),
                async _ =>
                {
                    KernSeederResult result = await runner.RunAsync("bench.postgres", cancellationToken: ct);
                    Assert.Single(result.Executions);
                    Assert.True(result.Executions[0].Executed);
                });

            long finalCount = await CountSeedRowsAsync(database.ConnectionString, ct);
            Assert.Equal(_seedRowCount, finalCount);
            HotPathBenchmarkMetrics.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Seeder Initial [PostgreSQL, {_seedRowCount} rows]: {initialElapsed.TotalMilliseconds:F2} ms"));
            HotPathBenchmarkMetrics.WriteResult(pgResult);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Seeder Re-run [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }
    }

    [Fact]
    public async Task ConcurrentMultiNodeSeeding_IsIdempotentAndEnforcesProductionGuard()
    {
        const int nodeCount = 16;
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Verify fail-closed Production guard under concurrent callers.
        ServiceCollection prodServices = new();
        prodServices.AddSingleton(new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        prodServices.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Production));
        prodServices.AddKernSeeders(static opt => opt.AddSeeder<InMemoryIdempotentSeeder>());

        await using (ServiceProvider prodSp = prodServices.BuildServiceProvider())
        {
            IKernSeederRunner prodRunner = prodSp.GetRequiredService<IKernSeederRunner>();
            Task[] guardTasks = new Task[nodeCount];
            for (int n = 0; n < nodeCount; n++)
            {
                guardTasks[n] = Task.Run(
                    () => Assert.ThrowsAsync<InvalidOperationException>(
                        () => prodRunner.RunAsync("bench.inmemory", allowProduction: true, cancellationToken: ct)),
                    ct);
            }

            await Task.WhenAll(guardTasks);
        }

        // InMemory concurrent seeding stress.
        ConcurrentDictionary<string, string> memRows = new(StringComparer.Ordinal);
        long memStart = Stopwatch.GetTimestamp();
        Task[] memTasks = new Task[nodeCount];
        for (int n = 0; n < nodeCount; n++)
        {
            memTasks[n] = Task.Run(async () =>
            {
                ServiceCollection s = new();
                s.AddSingleton(memRows);
                s.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development));
                s.AddKernSeeders(static opt => opt.AddSeeder<InMemoryIdempotentSeeder>());
                await using ServiceProvider sp = s.BuildServiceProvider();
                IKernSeederRunner runner = sp.GetRequiredService<IKernSeederRunner>();
                KernSeederResult result = await runner.RunAsync("bench.inmemory", cancellationToken: ct);
                Assert.Single(result.Executions);
            }, ct);
        }

        await Task.WhenAll(memTasks);
        TimeSpan memElapsed = Stopwatch.GetElapsedTime(memStart);
        Assert.Equal(_seedRowCount, memRows.Count);
        HotPathBenchmarkMetrics.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Seeder stress [InMemory]: {nodeCount} concurrent nodes in {memElapsed.TotalMilliseconds:F2} ms | rows={memRows.Count}"));

        // PostgreSQL multi-node concurrent seeding stress.
        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await EnsureSeedTableAsync(database.ConnectionString, ct);

            long pgStart = Stopwatch.GetTimestamp();
            Task[] pgTasks = new Task[nodeCount];
            for (int n = 0; n < nodeCount; n++)
            {
                pgTasks[n] = Task.Run(async () =>
                {
                    ServiceCollection s = new();
                    s.AddSingleton(new SeedDbConfig(database.ConnectionString));
                    s.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development));
                    s.AddKernSeeders(static opt => opt.AddSeeder<PostgresIdempotentSeeder>());
                    await using ServiceProvider sp = s.BuildServiceProvider();
                    IKernSeederRunner runner = sp.GetRequiredService<IKernSeederRunner>();
                    KernSeederResult result = await runner.RunAsync("bench.postgres", cancellationToken: ct);
                    Assert.Single(result.Executions);
                }, ct);
            }

            await Task.WhenAll(pgTasks);
            TimeSpan pgElapsed = Stopwatch.GetElapsedTime(pgStart);
            long finalRows = await CountSeedRowsAsync(database.ConnectionString, ct);
            Assert.Equal(_seedRowCount, finalRows);
            HotPathBenchmarkMetrics.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Seeder stress [PostgreSQL]: {nodeCount} concurrent nodes in {pgElapsed.TotalMilliseconds:F2} ms | rows={finalRows}"));
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Seeder stress [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }
    }

    private static async Task EnsureSeedTableAsync(string connectionString, CancellationToken ct)
    {
        await using NpgsqlConnection conn = new(connectionString);
        await conn.OpenAsync(ct);
        await using NpgsqlCommand cmd = new(
            "CREATE TABLE IF NOT EXISTS kern_seeder_stress_items (slug text PRIMARY KEY, label text NOT NULL);",
            conn);
        _ = await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> CountSeedRowsAsync(string connectionString, CancellationToken ct)
    {
        await using NpgsqlConnection conn = new(connectionString);
        await conn.OpenAsync(ct);
        await using NpgsqlCommand cmd = new("SELECT COUNT(*) FROM kern_seeder_stress_items;", conn);
        object? result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private sealed record SeedDbConfig(string ConnectionString);

    private sealed class InMemoryIdempotentSeeder(ConcurrentDictionary<string, string> rows) : IKernSeeder
    {
        public string Name => "bench.inmemory";
        public int Order => 10;
        public bool AllowInProduction => false;

        public Task SeedAsync(CancellationToken cancellationToken = default)
        {
            for (int i = 0; i < _seedRowCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = string.Create(CultureInfo.InvariantCulture, $"item-{i:D3}");
                rows.TryAdd(key, $"Label {i}");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class PostgresIdempotentSeeder(SeedDbConfig config) : IKernSeeder
    {
        public string Name => "bench.postgres";
        public int Order => 10;
        public bool AllowInProduction => false;

        public async Task SeedAsync(CancellationToken cancellationToken = default)
        {
            await using NpgsqlConnection conn = new(config.ConnectionString);
            await conn.OpenAsync(cancellationToken);
            await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(cancellationToken);

            await using (NpgsqlCommand lockCmd = new("SELECT pg_advisory_xact_lock(739182699);", conn, tx))
            {
                _ = await lockCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            string[] slugs = new string[_seedRowCount];
            string[] labels = new string[_seedRowCount];
            for (int i = 0; i < _seedRowCount; i++)
            {
                slugs[i] = string.Create(CultureInfo.InvariantCulture, $"item-{i:D3}");
                labels[i] = string.Create(CultureInfo.InvariantCulture, $"Label {i}");
            }

            await using (NpgsqlCommand insertCmd = new(
                "INSERT INTO kern_seeder_stress_items (slug, label) SELECT * FROM unnest(@slugs, @labels) ON CONFLICT (slug) DO NOTHING;",
                conn,
                tx))
            {
                insertCmd.Parameters.AddWithValue("slugs", slugs);
                insertCmd.Parameters.AddWithValue("labels", labels);
                _ = await insertCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Kern.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
