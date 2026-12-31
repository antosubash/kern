namespace Kern.LoadTest;

public sealed record LoadTestReport(
    int SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    string Mode,
    int WebNodeCount,
    bool HasWorkerNode,
    string Backplane,
    LoadTestParameters Parameters,
    LoadTestEnvironment Environment,
    IReadOnlyList<LoadTestScenarioResult> Scenarios,
    bool Passed,
    double TotalDurationMs);

public sealed record LoadTestParameters(
    int DurationSeconds,
    int WarmupSeconds,
    int Concurrency,
    int RealtimeClients,
    int QueueJobs);

public sealed record LoadTestEnvironment(
    string DotNetVersion,
    string OsDescription,
    string Architecture,
    int ProcessorCount);

public sealed record LoadTestScenarioResult(
    string Name,
    string Status,
    long Operations,
    string Unit,
    double Throughput,
    double DurationMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MinMs,
    double MaxMs,
    long Errors,
    double? DeliveryRatio,
    string Notes);
