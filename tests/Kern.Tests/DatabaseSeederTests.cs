using Kern.Cli;
using Kern.Core;
using Kern.Data.Seeding;
using Kern.Playground.Services;
using Kern.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class DatabaseSeederTests
{
    [Fact]
    public async Task Runner_ExecutesInDeterministicOrderAndSupportsDryRun()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string> log = [];

        ServiceCollection services = new();
        services.AddSingleton(log);
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development));
        services.AddKernSeeders(static opt =>
        {
            opt.AddSeeder<SecondSeeder>();
            opt.AddSeeder<FirstSeeder>();
            opt.AddSeeder<AlphaZeroSeeder>();
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernSeederRunner runner = sp.GetRequiredService<IKernSeederRunner>();

        // Dry run returns planned order without invoking SeedAsync.
        KernSeederResult dry = await runner.RunAsync(dryRun: true, cancellationToken: ct);
        Assert.True(dry.DryRun);
        Assert.Empty(log);
        Assert.Equal(["alpha.zero", "first.seed", "second.seed"], dry.Executions.Select(static e => e.Name).ToArray());
        Assert.All(dry.Executions, static e => Assert.False(e.Executed));

        // Real run invokes in deterministic (Order, Name) order.
        KernSeederResult real = await runner.RunAsync(cancellationToken: ct);
        Assert.False(real.DryRun);
        Assert.Equal(["alpha.zero", "first.seed", "second.seed"], log);
        Assert.All(real.Executions, static e => Assert.True(e.Executed));
    }

    [Fact]
    public async Task Runner_EnforcesFailClosedProductionGuard()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string> log = [];

        ServiceCollection services = new();
        services.AddSingleton(log);
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Production));
        services.AddKernSeeders(static opt =>
        {
            opt.AddSeeder<FirstSeeder>(); // AllowInProduction = false
            opt.AddSeeder<ProdSafeSeeder>(); // AllowInProduction = true
        });

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernSeederRunner runner = sp.GetRequiredService<IKernSeederRunner>();

        // Refuses non-production seeder even with allowProduction: true.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.RunAsync(seederName: "first.seed", allowProduction: true, cancellationToken: ct));

        // Refuses production-safe seeder without explicit allowProduction: true.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.RunAsync(seederName: "prod.safe", allowProduction: false, cancellationToken: ct));

        // Succeeds only when both AllowInProduction == true AND allowProduction == true.
        KernSeederResult result = await runner.RunAsync(seederName: "prod.safe", allowProduction: true, cancellationToken: ct);
        Assert.Single(result.Executions);
        Assert.Equal(["prod.safe"], log);
    }

    [Fact]
    public async Task RunnerAndCommand_RejectDuplicateNamesUnknownSeedersAndInvalidFlags()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Duplicate seeder names fail loudly.
        ServiceCollection dupServices = new();
        dupServices.AddSingleton(new List<string>());
        dupServices.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development));
        dupServices.AddKernSeeders(static opt =>
        {
            opt.AddSeeder<FirstSeeder>();
            opt.AddSeeder<DuplicateFirstSeeder>();
        });
        await using (ServiceProvider dupSp = dupServices.BuildServiceProvider())
        {
            IKernSeederRunner dupRunner = dupSp.GetRequiredService<IKernSeederRunner>();
            await Assert.ThrowsAsync<KernStartupException>(() => dupRunner.RunAsync(cancellationToken: ct));
        }

        // CLI flag validation.
        KernOptions options = new() { EnableStaticAssets = false };
        options.Packages.Add(new KernSeedingPackage(static s => s.AddSeeder<FirstSeeder>()));
        options.ConfigureServices = static s => s.AddSingleton(new List<string>());

        await using var app = KernApp.Build([], options);
        DbSeedCommand cmd = new();

        TestConsole badFlag = new();
        Assert.Equal(1, await cmd.ExecuteAsync(new KernCommandContext(app, ["--bogus"], badFlag, [], TimeProvider.System, options), ct));

        TestConsole dupFlag = new();
        Assert.Equal(1, await cmd.ExecuteAsync(new KernCommandContext(app, ["--dry-run", "--dry-run"], dupFlag, [], TimeProvider.System, options), ct));

        TestConsole unknownSeeder = new();
        Assert.Equal(1, await cmd.ExecuteAsync(new KernCommandContext(app, ["--seeder", "does.not.exist"], unknownSeeder, [], TimeProvider.System, options), ct));

        TestConsole okDry = new();
        Assert.Equal(0, await cmd.ExecuteAsync(new KernCommandContext(app, ["--dry-run"], okDry, [], TimeProvider.System, options), ct));
        Assert.Contains("first.seed", okDry.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Playground_KernTestAppSeedAsync_IsIdempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<global::Program> app = await KernTestApp<global::Program>.CreateAsync(cancellationToken: ct);

        KernSeederResult firstRun = await app.SeedAsync("playground.tasks", ct);
        Assert.Single(firstRun.Executions);

        ITaskRepository repo = app.Services.GetRequiredService<ITaskRepository>();
        int countAfterFirst = await repo.CountAsync(ct);

        KernSeederResult secondRun = await app.SeedAsync("playground.tasks", ct);
        Assert.Single(secondRun.Executions);

        int countAfterSecond = await repo.CountAsync(ct);
        Assert.Equal(countAfterFirst, countAfterSecond);
    }

    [Fact]
    public async Task Cli_MakeSeeder_ScaffoldsValidSeederFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-make-seeder-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "SampleApp.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RootNamespace>SampleApp</RootNamespace></PropertyGroup></Project>",
                ct);

            TestConsole console = new();
            int exitCode = await KernCliApp.RunAsync(
                ["make:seeder", "DemoTasks", "-o", tempDir],
                console,
                TimeProvider.System,
                ct);

            Assert.Equal(0, exitCode);
            string generatedPath = Path.Combine(tempDir, "Data", "Seeders", "DemoTasksSeeder.cs");
            Assert.True(File.Exists(generatedPath));
            string content = await File.ReadAllTextAsync(generatedPath, ct);
            Assert.Contains("public sealed class DemoTasksSeeder : IKernSeeder", content, StringComparison.Ordinal);
            Assert.Contains("public bool AllowInProduction => false;", content, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task KernPostgresPackage_WithKernSeedingPackage_DoesNotDuplicateDbSeedCommand()
    {
        KernOptions options = new() { EnableStaticAssets = false };
        options.Packages.Add(new Kern.Data.KernPostgresPackage<Kern.Playground.Data.PlaygroundDbContext>(
            static pg => pg.ConnectionString = "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern"));
        options.Packages.Add(new KernSeedingPackage(static s => s.AddSeeder<FirstSeeder>()));
        options.ConfigureServices = static s => s.AddSingleton(new List<string>());

        await using var app = KernApp.Build([], options);
        Assert.NotNull(app);
    }

    private sealed class AlphaZeroSeeder(List<string> log) : IKernSeeder
    {
        public string Name => "alpha.zero";
        public int Order => 0;
        public Task SeedAsync(CancellationToken cancellationToken = default)
        {
            log.Add(Name);
            return Task.CompletedTask;
        }
    }

    private sealed class FirstSeeder(List<string> log) : IKernSeeder
    {
        public string Name => "first.seed";
        public int Order => 10;
        public Task SeedAsync(CancellationToken cancellationToken = default)
        {
            log.Add(Name);
            return Task.CompletedTask;
        }
    }

    private sealed class DuplicateFirstSeeder(List<string> log) : IKernSeeder
    {
        public string Name => "first.seed";
        public int Order => 10;
        public Task SeedAsync(CancellationToken cancellationToken = default)
        {
            log.Add(Name);
            return Task.CompletedTask;
        }
    }

    private sealed class SecondSeeder(List<string> log) : IKernSeeder
    {
        public string Name => "second.seed";
        public int Order => 20;
        public Task SeedAsync(CancellationToken cancellationToken = default)
        {
            log.Add(Name);
            return Task.CompletedTask;
        }
    }

    private sealed class ProdSafeSeeder(List<string> log) : IKernSeeder
    {
        public string Name => "prod.safe";
        public int Order => 5;
        public bool AllowInProduction => true;
        public Task SeedAsync(CancellationToken cancellationToken = default)
        {
            log.Add(Name);
            return Task.CompletedTask;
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
