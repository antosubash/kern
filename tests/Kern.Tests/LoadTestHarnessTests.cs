using System.Text.Json;
using Kern.LoadTest;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class LoadTestHarnessTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _defaultRedisConnectionString = "127.0.0.1:6379";

    [Fact]
    public void Parse_SelfHostedDefaultsAndValidOverrides()
    {
        LoadTestParseResult defaults = LoadTestOptions.Parse(
            [],
            key => key switch
            {
                LoadTestOptions.PostgresEnvKey => _defaultPostgresConnectionString,
                LoadTestOptions.RedisEnvKey => _defaultRedisConnectionString,
                _ => null,
            });

        Assert.True(defaults.IsValid);
        Assert.NotNull(defaults.Options);
        Assert.False(defaults.Options.IsExternalCluster);
        Assert.Equal(LoadTestOptions.DefaultDurationSeconds, defaults.Options.DurationSeconds);
        Assert.Equal(LoadTestOptions.DefaultWarmupSeconds, defaults.Options.WarmupSeconds);
        Assert.Equal(LoadTestOptions.DefaultConcurrency, defaults.Options.Concurrency);
        Assert.Equal(LoadTestOptions.DefaultRealtimeClients, defaults.Options.RealtimeClients);
        Assert.Equal(LoadTestOptions.DefaultQueueJobs, defaults.Options.QueueJobs);
        Assert.Equal(_defaultPostgresConnectionString, defaults.Options.DatabaseConnectionString);
        Assert.Equal(_defaultRedisConnectionString, defaults.Options.RedisConnectionString);

        string rendered = defaults.Options.ToString();
        Assert.DoesNotContain("Password=", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kern;Username", rendered, StringComparison.OrdinalIgnoreCase);

        LoadTestParseResult custom = LoadTestOptions.Parse(
            [
                "--duration", "5",
                "--warmup", "0",
                "--concurrency", "4",
                "--realtime-clients", "2",
                "--queue-jobs", "25",
                "--web-urls", "http://127.0.0.1:5001,http://127.0.0.1:5002",
                "--markdown-out", "artifacts/load.md",
                "--json-out", "artifacts/load.json",
            ],
            static _ => null);

        Assert.True(custom.IsValid);
        Assert.NotNull(custom.Options);
        Assert.True(custom.Options.IsExternalCluster);
        Assert.Equal(2, custom.Options.WebUrls.Count);
        Assert.Equal(5, custom.Options.DurationSeconds);
        Assert.Equal(0, custom.Options.WarmupSeconds);
        Assert.Equal(4, custom.Options.Concurrency);
        Assert.Equal(2, custom.Options.RealtimeClients);
        Assert.Equal(25, custom.Options.QueueJobs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("positional")]
    [InlineData("--unknown")]
    [InlineData("--duration")]
    public void Parse_RejectsInvalidSingleArguments(string arg)
    {
        LoadTestParseResult result = LoadTestOptions.Parse(
            [arg],
            key => key switch
            {
                LoadTestOptions.PostgresEnvKey => _defaultPostgresConnectionString,
                LoadTestOptions.RedisEnvKey => _defaultRedisConnectionString,
                _ => null,
            });

        Assert.False(result.IsValid);
        Assert.NotEmpty(result.Errors);
    }

    [Theory]
    [InlineData("--duration", "")]
    [InlineData("--duration", "   ")]
    [InlineData("--duration", "ten")]
    [InlineData("--duration", "0")]
    [InlineData("--duration", "-1")]
    [InlineData("--duration", "301")]
    [InlineData("--warmup", "-1")]
    [InlineData("--warmup", "61")]
    [InlineData("--concurrency", "0")]
    [InlineData("--concurrency", "129")]
    [InlineData("--realtime-clients", "0")]
    [InlineData("--realtime-clients", "65")]
    [InlineData("--queue-jobs", "0")]
    [InlineData("--queue-jobs", "5001")]
    [InlineData("--web-urls", "not-a-url")]
    [InlineData("--web-urls", "ftp://127.0.0.1:5001")]
    [InlineData("--web-urls", "http://user:pass@127.0.0.1:5001")]
    [InlineData("--web-urls", "http://127.0.0.1:5001,http://127.0.0.1:5001")]
    [InlineData("--web-urls", "http://127.0.0.1:5001,")]
    [InlineData("--web-urls", " http://127.0.0.1:5001")]
    [InlineData("--web-urls", "http://127.0.0.1:5001?token=secret")]
    [InlineData("--markdown-out", "  report.md")]
    [InlineData("--json-out", "")]
    public void Parse_RejectsBadFlagValues(string flag, string value)
    {
        LoadTestParseResult result = LoadTestOptions.Parse(
            [flag, value],
            key => key switch
            {
                LoadTestOptions.PostgresEnvKey => _defaultPostgresConnectionString,
                LoadTestOptions.RedisEnvKey => _defaultRedisConnectionString,
                _ => null,
            });

        Assert.False(result.IsValid);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parse_RejectsDuplicatesOversizedArgsAndMissingSelfHostedEnv()
    {
        string oversized = new('a', LoadTestOptions.MaxArgumentLength + 1);
        LoadTestParseResult result = LoadTestOptions.Parse(
            [
                "--duration", "5",
                "--duration", "10",
                "--markdown-out", oversized,
                "--unknown-flag", "1",
            ],
            static _ => null);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, static e => e.Contains("Duplicate flag '--duration'", StringComparison.Ordinal));
        Assert.Contains(result.Errors, static e => e.Contains("exceeds maximum length", StringComparison.Ordinal));
        Assert.Contains(result.Errors, static e => e.Contains("Unknown flag '--unknown-flag'", StringComparison.Ordinal));
        Assert.Contains(result.Errors, static e => e.Contains(LoadTestOptions.PostgresEnvKey, StringComparison.Ordinal));
        Assert.Contains(result.Errors, static e => e.Contains(LoadTestOptions.RedisEnvKey, StringComparison.Ordinal));
    }

    [Fact]
    public void ReportWriter_RedactsSecretsPasswordsTokensApiKeysAndEmails()
    {
        FakeTimeProvider fakeTime = new(new DateTimeOffset(2026, 12, 31, 4, 0, 0, TimeSpan.Zero));
        LoadTestReport report = new(
            SchemaVersion: 1,
            GeneratedAtUtc: fakeTime.GetUtcNow(),
            Mode: "self-hosted",
            WebNodeCount: 2,
            HasWorkerNode: true,
            Backplane: "redis",
            Parameters: new LoadTestParameters(8, 1, 8, 4, 100),
            Environment: new LoadTestEnvironment(".NET 11.0", "Linux", "X64", 4),
            Scenarios:
            [
                new LoadTestScenarioResult(
                    Name: "api-writes",
                    Status: "failed",
                    Operations: 10,
                    Unit: "req/s",
                    Throughput: 5.0,
                    DurationMs: 2000,
                    P50Ms: 10,
                    P95Ms: 20,
                    P99Ms: 30,
                    MinMs: 5,
                    MaxMs: 35,
                    Errors: 1,
                    DeliveryRatio: null,
                    Notes: "Host=db;Password=super-secret-pw;Authorization: Bearer eyJhbGciOiJIUzI1NiJ9;api_key=sk_live_1234567890abcdef;user=admin@example.com"),
            ],
            Passed: false,
            TotalDurationMs: 2000);

        string markdown = LoadTestReportWriter.ToMarkdown(report);
        string json = LoadTestReportWriter.ToJson(report);

        string[] forbidden =
        [
            "super-secret-pw",
            "eyJhbGciOiJIUzI1NiJ9",
            "sk_live_1234567890abcdef",
            "admin@example.com",
        ];

        foreach (string secret in forbidden)
        {
            Assert.DoesNotContain(secret, markdown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, json, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("[REDACTED]", markdown, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_SelfHostedCluster_RunsAllFourScenariosAndWritesReports()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string postgresAdmin = Environment.GetEnvironmentVariable(LoadTestOptions.PostgresEnvKey) is { Length: > 0 } pg
            ? pg
            : _defaultPostgresConnectionString;
        string redisUrl = Environment.GetEnvironmentVariable(LoadTestOptions.RedisEnvKey) is { Length: > 0 } redis
            ? redis
            : _defaultRedisConnectionString;

        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-loadtest-{Guid.NewGuid():N}");
        string mdPath = Path.Combine(tempDir, "report.md");
        string jsonPath = Path.Combine(tempDir, "report.json");

        try
        {
            LoadTestParseResult parse = LoadTestOptions.Parse(
                [
                    "--duration", "2",
                    "--warmup", "0",
                    "--concurrency", "2",
                    "--realtime-clients", "2",
                    "--queue-jobs", "20",
                    "--database-url", postgresAdmin,
                    "--redis-url", redisUrl,
                    "--markdown-out", mdPath,
                    "--json-out", jsonPath,
                ]);
            Assert.True(parse.IsValid);
            Assert.NotNull(parse.Options);

            LoadTestReport report = await Kern.LoadTest.Program.ExecuteAsync(parse.Options, TimeProvider.System, ct);
            await LoadTestReportWriter.WriteOutputsAsync(report, mdPath, jsonPath, ct);

            Assert.True(report.Passed, LoadTestReportWriter.ToMarkdown(report));
            Assert.Equal("self-hosted", report.Mode);
            Assert.Equal(2, report.WebNodeCount);
            Assert.True(report.HasWorkerNode);
            Assert.Equal(4, report.Scenarios.Count);

            string[] expectedScenarios = ["page-loads", "api-writes", "queue-throughput", "realtime-fanout"];
            foreach (string name in expectedScenarios)
            {
                LoadTestScenarioResult scenario = Assert.Single(report.Scenarios, s => string.Equals(s.Name, name, StringComparison.Ordinal));
                Assert.Equal("passed", scenario.Status);
                Assert.Equal(0, scenario.Errors);
                Assert.True(scenario.Operations > 0);
                Assert.True(scenario.Throughput > 0);
            }

            LoadTestScenarioResult realtime = Assert.Single(report.Scenarios, static s => s.Name == "realtime-fanout");
            Assert.Equal(1.0, realtime.DeliveryRatio);

            byte[] markdownBytes = await File.ReadAllBytesAsync(mdPath, ct);
            Assert.False(markdownBytes.Length >= 3 && markdownBytes[0] == 0xEF && markdownBytes[1] == 0xBB && markdownBytes[2] == 0xBF);
            string markdown = await File.ReadAllTextAsync(mdPath, ct);
            Assert.Contains("| Scenario | Status | Ops | Throughput | p50 | p95 | p99 | Errors | Notes |", markdown, StringComparison.Ordinal);
            Assert.Contains("`page-loads`", markdown, StringComparison.Ordinal);
            Assert.Contains("`api-writes`", markdown, StringComparison.Ordinal);
            Assert.Contains("`queue-throughput`", markdown, StringComparison.Ordinal);
            Assert.Contains("`realtime-fanout`", markdown, StringComparison.Ordinal);

            byte[] jsonBytes = await File.ReadAllBytesAsync(jsonPath, ct);
            Assert.False(jsonBytes.Length >= 3 && jsonBytes[0] == 0xEF && jsonBytes[1] == 0xBB && jsonBytes[2] == 0xBF);
            string json = await File.ReadAllTextAsync(jsonPath, ct);
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(4, doc.RootElement.GetProperty("scenarios").GetArrayLength());
            Assert.DoesNotContain("Password=", markdown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Password=", json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
