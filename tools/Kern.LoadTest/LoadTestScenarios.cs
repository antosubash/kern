using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.InteropServices;

namespace Kern.LoadTest;

public static class LoadTestScenarios
{
    public static async Task<LoadTestReport> RunAllAsync(
        LoadTestOptions options,
        IReadOnlyList<Uri> webUrls,
        LoadTestClusterHost? selfHostedCluster,
        HttpClient httpClient,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(webUrls);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(timeProvider);

        long totalStart = Stopwatch.GetTimestamp();
        List<LoadTestScenarioResult> results = [];

        results.Add(await RunPageLoadsAsync(options, webUrls, httpClient, cancellationToken));
        results.Add(await RunApiWritesAsync(options, webUrls, httpClient, cancellationToken));

        string? databaseUrl = selfHostedCluster?.ConnectionString ?? options.DatabaseConnectionString;
        if (!string.IsNullOrWhiteSpace(databaseUrl))
        {
            // Allow outbox and background jobs staged by Scenario 2 to finish draining before measuring Scenarios 3 and 4.
            await LoadTestQueueAndRealtimeScenarios.WaitForClusterDrainAsync(databaseUrl, TimeSpan.FromSeconds(30), cancellationToken);
        }

        results.Add(await LoadTestQueueAndRealtimeScenarios.RunQueueThroughputAsync(
            options,
            webUrls,
            selfHostedCluster,
            httpClient,
            timeProvider,
            cancellationToken));
        results.Add(await LoadTestQueueAndRealtimeScenarios.RunRealtimeFanoutAsync(
            options,
            webUrls,
            httpClient,
            cancellationToken));

        double totalDurationMs = Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds;
        bool passed = results.All(static r => string.Equals(r.Status, "passed", StringComparison.Ordinal) ||
                                              string.Equals(r.Status, "skipped", StringComparison.Ordinal));

        return new LoadTestReport(
            SchemaVersion: 1,
            GeneratedAtUtc: timeProvider.GetUtcNow(),
            Mode: selfHostedCluster is not null ? "self-hosted" : "external",
            WebNodeCount: webUrls.Count,
            HasWorkerNode: selfHostedCluster is not null,
            Backplane: selfHostedCluster is not null ? "redis" : "external",
            Parameters: new LoadTestParameters(
                options.DurationSeconds,
                options.WarmupSeconds,
                options.Concurrency,
                options.RealtimeClients,
                options.QueueJobs),
            Environment: new LoadTestEnvironment(
                DotNetVersion: RuntimeInformation.FrameworkDescription,
                OsDescription: RuntimeInformation.OSDescription,
                Architecture: RuntimeInformation.ProcessArchitecture.ToString(),
                ProcessorCount: Environment.ProcessorCount),
            Scenarios: results,
            Passed: passed,
            TotalDurationMs: totalDurationMs);
    }

    private static async Task<LoadTestScenarioResult> RunPageLoadsAsync(
        LoadTestOptions options,
        IReadOnlyList<Uri> webUrls,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        if (options.WarmupSeconds > 0)
        {
            _ = await RunConcurrentWindowAsync(
                options.Concurrency,
                TimeSpan.FromSeconds(options.WarmupSeconds),
                static _ => { },
                async (index, ct) =>
                {
                    Uri target = BuildPageUri(webUrls, index);
                    using HttpResponseMessage response = await httpClient.GetAsync(target, ct);
                    _ = await response.Content.ReadAsByteArrayAsync(ct);
                    return response.IsSuccessStatusCode;
                },
                cancellationToken);
        }

        LoadTestLatencyRecorder latency = new();
        long startTicks = Stopwatch.GetTimestamp();
        (long ops, long errors) = await RunConcurrentWindowAsync(
            options.Concurrency,
            TimeSpan.FromSeconds(options.DurationSeconds),
            latency.Record,
            async (index, ct) =>
            {
                Uri target = BuildPageUri(webUrls, index);
                using HttpResponseMessage response = await httpClient.GetAsync(target, ct);
                _ = await response.Content.ReadAsByteArrayAsync(ct);
                return response.IsSuccessStatusCode;
            },
            cancellationToken);

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTicks);
        LoadTestLatencySummary summary = latency.Summarize();
        double throughput = ops / Math.Max(elapsed.TotalSeconds, 0.001);
        bool passed = ops > 0 && errors == 0;

        return new LoadTestScenarioResult(
            Name: "page-loads",
            Status: passed ? "passed" : "failed",
            Operations: ops,
            Unit: "req/s",
            Throughput: throughput,
            DurationMs: elapsed.TotalMilliseconds,
            P50Ms: summary.P50Ms,
            P95Ms: summary.P95Ms,
            P99Ms: summary.P99Ms,
            MinMs: summary.MinMs,
            MaxMs: summary.MaxMs,
            Errors: errors,
            DeliveryRatio: null,
            Notes: string.Create(CultureInfo.InvariantCulture, $"GET / & GET /ssr round-robin across {webUrls.Count} web node(s)"));
    }

    private static async Task<LoadTestScenarioResult> RunApiWritesAsync(
        LoadTestOptions options,
        IReadOnlyList<Uri> webUrls,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        if (options.WarmupSeconds > 0)
        {
            _ = await RunConcurrentWindowAsync(
                options.Concurrency,
                TimeSpan.FromSeconds(options.WarmupSeconds),
                static _ => { },
                async (index, ct) => await ExecuteWriteReadPairAsync(webUrls, httpClient, index, "warmup", ct),
                cancellationToken);
        }

        LoadTestLatencyRecorder latency = new();
        long startTicks = Stopwatch.GetTimestamp();
        (long pairs, long errors) = await RunConcurrentWindowAsync(
            options.Concurrency,
            TimeSpan.FromSeconds(options.DurationSeconds),
            latency.Record,
            async (index, ct) => await ExecuteWriteReadPairAsync(webUrls, httpClient, index, "load", ct),
            cancellationToken);

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTicks);
        LoadTestLatencySummary summary = latency.Summarize();
        long totalRequests = pairs * 2;
        double throughput = totalRequests / Math.Max(elapsed.TotalSeconds, 0.001);
        bool passed = pairs > 0 && errors == 0;

        return new LoadTestScenarioResult(
            Name: "api-writes",
            Status: passed ? "passed" : "failed",
            Operations: totalRequests,
            Unit: "req/s",
            Throughput: throughput,
            DurationMs: elapsed.TotalMilliseconds,
            P50Ms: summary.P50Ms,
            P95Ms: summary.P95Ms,
            P99Ms: summary.P99Ms,
            MinMs: summary.MinMs,
            MaxMs: summary.MaxMs,
            Errors: errors,
            DeliveryRatio: null,
            Notes: string.Create(CultureInfo.InvariantCulture, $"{pairs} POST /api/tasks + {pairs} cross-node GET /api/tasks?page=1&perPage=10"));
    }

    private static async Task<bool> ExecuteWriteReadPairAsync(
        IReadOnlyList<Uri> webUrls,
        HttpClient httpClient,
        int index,
        string phase,
        CancellationToken cancellationToken)
    {
        Uri writeBase = webUrls[index % webUrls.Count];
        Uri readBase = webUrls[(index + 1) % webUrls.Count];

        using HttpResponseMessage writeResponse = await httpClient.PostAsJsonAsync(
            new Uri(writeBase, "api/tasks"),
            new { title = $"Load {phase} task {index}", notes = "Multi-node API write test." },
            cancellationToken);
        _ = await writeResponse.Content.ReadAsByteArrayAsync(cancellationToken);
        if (!writeResponse.IsSuccessStatusCode)
        {
            return false;
        }

        using HttpResponseMessage readResponse = await httpClient.GetAsync(
            new Uri(readBase, "api/tasks?page=1&perPage=10"),
            cancellationToken);
        _ = await readResponse.Content.ReadAsByteArrayAsync(cancellationToken);
        return readResponse.IsSuccessStatusCode;
    }

    private static async Task<(long Operations, long Errors)> RunConcurrentWindowAsync(
        int concurrency,
        TimeSpan duration,
        Action<TimeSpan> recordLatency,
        Func<int, CancellationToken, Task<bool>> operation,
        CancellationToken cancellationToken)
    {
        long deadlineTicks = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        long ops = 0;
        long errors = 0;
        int sequence = 0;

        Task[] workers = new Task[concurrency];
        for (int w = 0; w < concurrency; w++)
        {
            workers[w] = Task.Run(async () =>
            {
                while (Stopwatch.GetTimestamp() < deadlineTicks && !cancellationToken.IsCancellationRequested)
                {
                    int idx = Interlocked.Increment(ref sequence) - 1;
                    long start = Stopwatch.GetTimestamp();
                    try
                    {
                        bool ok = await operation(idx, cancellationToken);
                        recordLatency(Stopwatch.GetElapsedTime(start));
                        if (ok)
                        {
                            Interlocked.Increment(ref ops);
                        }
                        else
                        {
                            Interlocked.Increment(ref errors);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
#pragma warning disable CA1031 // Count transient HTTP failures as errors in load-test metrics rather than aborting the run.
                    catch (Exception)
#pragma warning restore CA1031
                    {
                        recordLatency(Stopwatch.GetElapsedTime(start));
                        Interlocked.Increment(ref errors);
                    }
                }
            }, cancellationToken);
        }

        await Task.WhenAll(workers);
        return (ops, errors);
    }

    private static Uri BuildPageUri(IReadOnlyList<Uri> webUrls, int index)
    {
        Uri baseUri = webUrls[index % webUrls.Count];
        string path = (index & 1) == 0 ? "" : "ssr";
        return new Uri(baseUri, path);
    }
}
