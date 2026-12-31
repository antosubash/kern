using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Threading.Channels;
using Kern.Jobs;
using Kern.Playground.Jobs;
using Kern.Playground.Services;
using Kern.Realtime;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kern.LoadTest;

internal static class LoadTestQueueAndRealtimeScenarios
{
    private const string _tasksChannel = "tasks";
    private const int _queueTaskIdBase = 1_000_000;
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan _probeTimeout = TimeSpan.FromSeconds(10);

    public static async Task<LoadTestScenarioResult> RunQueueThroughputAsync(
        LoadTestOptions options,
        IReadOnlyList<Uri> webUrls,
        LoadTestClusterHost? selfHostedCluster,
        HttpClient httpClient,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (selfHostedCluster is not null)
        {
            return await RunSelfHostedQueueScenarioAsync(options, selfHostedCluster, timeProvider, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(options.DatabaseConnectionString))
        {
            return new LoadTestScenarioResult(
                Name: "queue-throughput",
                Status: "skipped",
                Operations: 0,
                Unit: "jobs/s",
                Throughput: 0,
                DurationMs: 0,
                P50Ms: 0,
                P95Ms: 0,
                P99Ms: 0,
                MinMs: 0,
                MaxMs: 0,
                Errors: 0,
                DeliveryRatio: null,
                Notes: "Skipped DB queue drain verification (--database-url not provided).");
        }

        return await RunExternalQueueScenarioAsync(options, webUrls, httpClient, options.DatabaseConnectionString, cancellationToken);
    }

    public static async Task<LoadTestScenarioResult> RunRealtimeFanoutAsync(
        LoadTestOptions options,
        IReadOnlyList<Uri> webUrls,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        Uri writeNode = webUrls[0];
        Uri readNode = webUrls.Count > 1 ? webUrls[1] : webUrls[0];
        Uri hubUri = new(readNode, "_kern/realtime");
        int clientCount = options.RealtimeClients;
        int probeCount = Math.Clamp(options.DurationSeconds * 4, 8, 40);

        List<HubConnection> connections = new(clientCount);
        List<IDisposable> handlers = new(clientCount);
        Channel<(int ClientIndex, long ReceivedTicks)>[] clientChannels = new Channel<(int, long)>[clientCount];

        try
        {
            for (int i = 0; i < clientCount; i++)
            {
                int clientIndex = i;
                Channel<(int, long)> channel = Channel.CreateUnbounded<(int, long)>();
                clientChannels[i] = channel;

                HubConnection connection = new HubConnectionBuilder()
                    .WithUrl(hubUri)
                    .Build();

                IDisposable handler = connection.On<RealtimeClientEvent>(
                    KernRealtimeHub.ClientEventMethod,
                    evt =>
                    {
                        if (string.Equals(evt.Channel, _tasksChannel, StringComparison.Ordinal) &&
                            (string.Equals(evt.Event, "invalidate", StringComparison.Ordinal) ||
                             string.Equals(evt.Event, "task.created", StringComparison.Ordinal)))
                        {
                            channel.Writer.TryWrite((clientIndex, Stopwatch.GetTimestamp()));
                        }
                    });

                await connection.StartAsync(cancellationToken);
                await connection.InvokeAsync("Subscribe", _tasksChannel, cancellationToken);
                connections.Add(connection);
                handlers.Add(handler);
            }

            // Short settle window so group registration and backplane routing are active before the first probe.
            await Task.Delay(50, cancellationToken);

            LoadTestLatencyRecorder latency = new();
            long delivered = 0;
            long errors = 0;
            long expected = (long)probeCount * clientCount;
            long totalStart = Stopwatch.GetTimestamp();

            for (int probe = 0; probe < probeCount; probe++)
            {
                long probeStart = Stopwatch.GetTimestamp();
                using (HttpResponseMessage response = await httpClient.PostAsJsonAsync(
                    new Uri(writeNode, "api/tasks"),
                    new { title = $"Realtime Probe {probe}", notes = "Cross-node SignalR fan-out test." },
                    cancellationToken))
                {
                    _ = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        errors += clientCount;
                        continue;
                    }
                }

                using CancellationTokenSource probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeCts.CancelAfter(_probeTimeout);

                for (int c = 0; c < clientCount; c++)
                {
                    try
                    {
                        (_, long receivedTicks) = await clientChannels[c].Reader.ReadAsync(probeCts.Token);
                        latency.Record(Stopwatch.GetElapsedTime(probeStart, receivedTicks));
                        delivered++;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        errors++;
                    }
                }
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(totalStart);
            LoadTestLatencySummary summary = latency.Summarize();
            double ratio = expected > 0 ? delivered / (double)expected : 0;
            double throughput = delivered / Math.Max(elapsed.TotalSeconds, 0.001);
            bool passed = errors == 0 && delivered == expected;

            string topologyNote = webUrls.Count > 1
                ? "web-a -> Redis -> web-b tasks channel"
                : "single-node tasks channel";

            return new LoadTestScenarioResult(
                Name: "realtime-fanout",
                Status: passed ? "passed" : "failed",
                Operations: delivered,
                Unit: "events/s",
                Throughput: throughput,
                DurationMs: elapsed.TotalMilliseconds,
                P50Ms: summary.P50Ms,
                P95Ms: summary.P95Ms,
                P99Ms: summary.P99Ms,
                MinMs: summary.MinMs,
                MaxMs: summary.MaxMs,
                Errors: errors,
                DeliveryRatio: ratio,
                Notes: string.Create(CultureInfo.InvariantCulture, $"{clientCount} clients x {probeCount} probes ({topologyNote})"));
        }
        finally
        {
            foreach (IDisposable handler in handlers)
            {
                handler.Dispose();
            }

            foreach (HubConnection connection in connections)
            {
                try
                {
                    await connection.StopAsync(CancellationToken.None);
                }
#pragma warning disable CA1031 // Best-effort shutdown of load-test SignalR connections.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
                finally
                {
                    await connection.DisposeAsync();
                }
            }
        }
    }

    public static async Task<bool> WaitForClusterDrainAsync(
        string connectionString,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);

        using PeriodicTimer timer = new(_pollInterval);
        while (true)
        {
            long remaining = await QueryRemainingWorkAsync(connection, cancellationToken);
            if (remaining == 0)
            {
                return true;
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(timeoutCts.Token))
                {
                    return false;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    private static async Task<LoadTestScenarioResult> RunSelfHostedQueueScenarioAsync(
        LoadTestOptions options,
        LoadTestClusterHost cluster,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        int jobCount = options.QueueJobs;
        ITaskAuditLog workerAuditLog = cluster.Worker.Services.GetRequiredService<ITaskAuditLog>();
        ITaskAuditLog webAAuditLog = cluster.WebA.Services.GetRequiredService<ITaskAuditLog>();
        ITaskAuditLog webBAuditLog = cluster.WebB.Services.GetRequiredService<ITaskAuditLog>();

        long baselineFailed = await GetFailedJobsCountAsync(cluster.ConnectionString, cancellationToken);
        ConcurrentDictionary<int, DateTimeOffset> enqueuedAtByTaskId = new();

        long startTicks = Stopwatch.GetTimestamp();
        await using (AsyncServiceScope scope = cluster.WebA.Services.CreateAsyncScope())
        {
            IKernQueue queue = scope.ServiceProvider.GetRequiredService<IKernQueue>();
            for (int i = 0; i < jobCount; i++)
            {
                int taskId = _queueTaskIdBase + i;
                enqueuedAtByTaskId[taskId] = timeProvider.GetUtcNow();
                _ = await queue.DispatchAsync(
                    new AuditTaskCreatedJob(taskId, $"LoadTest Queue Job {i}"),
                    cancellationToken: cancellationToken);
            }
        }

        TimeSpan drainTimeout = TimeSpan.FromSeconds(Math.Clamp(Math.Max(30, jobCount / 5), 30, 120));
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(drainTimeout);

        Dictionary<int, DateTimeOffset> observed = new();
        using PeriodicTimer timer = new(_pollInterval);
        bool timedOut = false;

        while (observed.Count < jobCount)
        {
            foreach (TaskAuditEntry entry in workerAuditLog.GetEntries())
            {
                if (enqueuedAtByTaskId.ContainsKey(entry.TaskId))
                {
                    observed.TryAdd(entry.TaskId, entry.RecordedAt);
                }
            }

            if (observed.Count >= jobCount)
            {
                break;
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(timeoutCts.Token))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                break;
            }
        }

        if (!timedOut)
        {
            _ = await WaitForClusterDrainAsync(cluster.ConnectionString, TimeSpan.FromSeconds(15), cancellationToken);
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTicks);
        long failedAfter = await GetFailedJobsCountAsync(cluster.ConnectionString, cancellationToken);
        long newFailures = Math.Max(0, failedAfter - baselineFailed);
        long leakedToWebNodes = webAAuditLog.GetEntries().Count(e => enqueuedAtByTaskId.ContainsKey(e.TaskId))
                                + webBAuditLog.GetEntries().Count(e => enqueuedAtByTaskId.ContainsKey(e.TaskId));

        LoadTestLatencyRecorder latency = new();
        foreach ((int taskId, DateTimeOffset recordedAt) in observed)
        {
            if (enqueuedAtByTaskId.TryGetValue(taskId, out DateTimeOffset enqueuedAt))
            {
                TimeSpan delta = recordedAt - enqueuedAt;
                latency.Record(delta < TimeSpan.Zero ? TimeSpan.Zero : delta);
            }
        }

        LoadTestLatencySummary summary = latency.Summarize();
        long missing = Math.Max(0, jobCount - observed.Count);
        long errors = missing + newFailures + leakedToWebNodes;
        double throughput = observed.Count / Math.Max(elapsed.TotalSeconds, 0.001);
        bool passed = !timedOut && errors == 0 && observed.Count == jobCount;

        return new LoadTestScenarioResult(
            Name: "queue-throughput",
            Status: passed ? "passed" : "failed",
            Operations: observed.Count,
            Unit: "jobs/s",
            Throughput: throughput,
            DurationMs: elapsed.TotalMilliseconds,
            P50Ms: summary.P50Ms,
            P95Ms: summary.P95Ms,
            P99Ms: summary.P99Ms,
            MinMs: summary.MinMs,
            MaxMs: summary.MaxMs,
            Errors: errors,
            DeliveryRatio: observed.Count / (double)jobCount,
            Notes: string.Create(
                CultureInfo.InvariantCulture,
                $"worker drained {observed.Count}/{jobCount} jobs, failed: {newFailures}, web-node leaks: {leakedToWebNodes}"));
    }

    private static async Task<LoadTestScenarioResult> RunExternalQueueScenarioAsync(
        LoadTestOptions options,
        IReadOnlyList<Uri> webUrls,
        HttpClient httpClient,
        string databaseUrl,
        CancellationToken cancellationToken)
    {
        int jobCount = options.QueueJobs;
        long baselineFailed = await GetFailedJobsCountAsync(databaseUrl, cancellationToken);
        long enqueueErrors = 0;

        long startTicks = Stopwatch.GetTimestamp();
        int nextIndex = 0;
        int workerCount = Math.Min(options.Concurrency, jobCount);
        Task[] workers = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            workers[w] = Task.Run(async () =>
            {
                while (true)
                {
                    int idx = Interlocked.Increment(ref nextIndex) - 1;
                    if (idx >= jobCount)
                    {
                        break;
                    }

                    Uri target = new(webUrls[idx % webUrls.Count], "api/tasks");
                    using HttpResponseMessage response = await httpClient.PostAsJsonAsync(
                        target,
                        new { title = $"Queue Load Task {idx}", notes = "External queue drain test." },
                        cancellationToken);
                    _ = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        Interlocked.Increment(ref enqueueErrors);
                    }
                }
            }, cancellationToken);
        }

        await Task.WhenAll(workers);
        bool drained = await WaitForClusterDrainAsync(
            databaseUrl,
            TimeSpan.FromSeconds(Math.Clamp(Math.Max(30, jobCount / 5), 30, 120)),
            cancellationToken);
        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTicks);

        long failedAfter = await GetFailedJobsCountAsync(databaseUrl, cancellationToken);
        long newFailures = Math.Max(0, failedAfter - baselineFailed);
        long totalErrors = enqueueErrors + newFailures + (drained ? 0 : 1);
        double throughput = jobCount / Math.Max(elapsed.TotalSeconds, 0.001);

        return new LoadTestScenarioResult(
            Name: "queue-throughput",
            Status: totalErrors == 0 && drained ? "passed" : "failed",
            Operations: jobCount,
            Unit: "jobs/s",
            Throughput: throughput,
            DurationMs: elapsed.TotalMilliseconds,
            P50Ms: elapsed.TotalMilliseconds / Math.Max(jobCount, 1),
            P95Ms: elapsed.TotalMilliseconds,
            P99Ms: elapsed.TotalMilliseconds,
            MinMs: 0,
            MaxMs: elapsed.TotalMilliseconds,
            Errors: totalErrors,
            DeliveryRatio: drained && enqueueErrors == 0 ? 1.0 : null,
            Notes: string.Create(
                CultureInfo.InvariantCulture,
                $"external cluster drain {(drained ? "complete" : "timed out")}, failed: {newFailures}"));
    }

    private static async Task<long> GetFailedJobsCountAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using NpgsqlCommand command = new(
            "SELECT CASE WHEN to_regclass('kern_failed_jobs') IS NULL THEN 0::bigint ELSE (SELECT COUNT(*) FROM kern_failed_jobs) END;",
            connection);
        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        return scalar is long count ? count : 0;
    }

    private static async Task<long> QueryRemainingWorkAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT
                (CASE WHEN to_regclass('kern_outbox_messages') IS NULL THEN 0::bigint
                      ELSE (SELECT COUNT(*) FROM kern_outbox_messages WHERE dispatched_at IS NULL AND failed_at IS NULL) END)
              + (CASE WHEN to_regclass('kern_jobs') IS NULL THEN 0::bigint
                      ELSE (SELECT COUNT(*) FROM kern_jobs) END);
            """;
        await using NpgsqlCommand command = new(sql, connection);
        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        return scalar is long count ? count : 0;
    }
}
