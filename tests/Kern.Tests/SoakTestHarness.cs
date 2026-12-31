using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Kern.Jobs;
using Kern.Jobs.Worker;
using Kern.Mail;
using Kern.Mail.Transports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Kern.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SoakTestGroup
{
    public const string Name = "Soak";
}

internal static partial class SoakTestHarness
{
    public const string DefaultQueue = "default";
    public const string SoakJobName = "soak.recording";
    public const int DefaultJobCount = 500;
    public const int DefaultWorkerCount = 4;
    public const int PushChunkSize = 2000;

    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    public static DateTimeOffset FixedNow { get; } = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    public static bool IsValidContainerName(string containerName) =>
        ContainerNameRegex().IsMatch(containerName);

    public static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    public static int ReadPositiveIntEnv(string name, int defaultValue)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value <= 0)
        {
            throw new ArgumentOutOfRangeException(name, raw, $"Environment variable '{name}' must be a positive integer.");
        }

        return value;
    }

    public static string WithPooling(string connectionString, int maxPoolSize = 16)
    {
        NpgsqlConnectionStringBuilder builder = new(connectionString)
        {
            Pooling = true,
            MaxPoolSize = maxPoolSize,
        };
        return builder.ConnectionString;
    }

    public static void Log(string message)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(message);
        Console.WriteLine(message);
    }

    public static async Task WaitForAllJobsAsync(
        SoakJobTracker tracker,
        int totalJobs,
        Task[] workerTasks,
        CancellationToken cancellationToken)
    {
        while (tracker.DistinctCompleted < totalJobs)
        {
            ThrowIfAnyFaulted(workerTasks);
            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        }
    }

    public static async Task WaitForEmptyQueueAsync(
        IQueueDriver driver,
        Task[] workerTasks,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            ThrowIfAnyFaulted(workerTasks);
            QueueSizes sizes;
            try
            {
                sizes = await driver.GetSizesAsync(DefaultQueue, cancellationToken);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
                continue;
            }

            if (sizes.Pending == 0 && sizes.Delayed == 0 && sizes.Reserved == 0 && sizes.Failed == 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        }
    }

    public static void ThrowIfAnyFaulted(Task[] tasks)
    {
        foreach (Task task in tasks)
        {
            if (task.IsFaulted && task.Exception is not null)
            {
                throw task.Exception.Flatten().InnerException ?? task.Exception;
            }
        }
    }

    public static async Task RestartDockerContainerAsync(string containerName, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("restart");
        startInfo.ArgumentList.Add(containerName);

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start 'docker restart'.");
        string stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"'docker restart {containerName}' exited with {process.ExitCode}: {stderr.Trim()}");
        }
    }

    public static async Task TerminateDatabaseBackendsAsync(
        string adminConnectionString,
        string databaseName,
        CancellationToken cancellationToken)
    {
        NpgsqlConnectionStringBuilder builder = new(adminConnectionString)
        {
            Pooling = false,
        };

        await using NpgsqlConnection adminConnection = new(builder.ConnectionString);
        await adminConnection.OpenAsync(cancellationToken);

        await using NpgsqlCommand command = new(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @dbName AND pid <> pg_backend_pid();",
            adminConnection);
        command.Parameters.AddWithValue("dbName", databaseName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static ServiceProvider CreateWorkerProvider(
        string connectionString,
        string workerId,
        SoakJobTracker tracker,
        int maxConcurrency,
        int batchSize,
        TimeSpan? lease = null,
        TimeSpan? heartbeat = null,
        TimeSpan? reapInterval = null,
        TimeProvider? clock = null,
        bool useClientClock = false)
    {
        ServiceCollection services = new();
        services.AddSingleton(tracker);
        services.AddSingleton<ILogger<KernQueueWorker>>(NullLogger<KernQueueWorker>.Instance);
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddKernJobs(options =>
        {
            options.DefaultQueue = DefaultQueue;
            options.WorkerId = workerId;
            options.PostgresConnectionString = connectionString;
            options.UseClientClock = useClientClock;
            options.MaxConcurrency = maxConcurrency;
            options.BatchSize = batchSize;
            options.Lease = lease ?? TimeSpan.FromSeconds(30);
            options.Heartbeat = heartbeat ?? TimeSpan.FromSeconds(10);
            options.ReapInterval = reapInterval ?? TimeSpan.FromSeconds(15);
            options.IdlePollMin = TimeSpan.FromMilliseconds(10);
            options.IdlePollMax = TimeSpan.FromMilliseconds(100);
            options.RegisterJob<SoakRecordingJob, SoakRecordingJobHandler>(name: SoakJobName);
        });

        return services.BuildServiceProvider();
    }

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerNameRegex();
}

internal sealed record SoakRecordingJob(int SequenceId) : IKernJob;

internal sealed record ScheduledSoakJob(int SequenceId) : IKernJob;

internal sealed class SoakJobTracker(int capacity, TimeSpan? delay = null)
{
    private readonly int[] _counts = new int[capacity];
    private int _distinctCompleted;

    public int DistinctCompleted => Volatile.Read(ref _distinctCompleted);

    public async Task RecordAsync(int sequenceId, CancellationToken cancellationToken)
    {
        int next = Interlocked.Increment(ref _counts[sequenceId]);
        if (next == 1)
        {
            Interlocked.Increment(ref _distinctCompleted);
        }

        if (delay is { } wait && wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken);
        }
    }

    public (int Missing, int Duplicates) VerifyCounts()
    {
        int missing = 0;
        int duplicates = 0;
        for (int i = 0; i < _counts.Length; i++)
        {
            int count = Volatile.Read(ref _counts[i]);
            if (count == 0)
            {
                missing++;
            }
            else if (count > 1)
            {
                duplicates += count - 1;
            }
        }

        return (missing, duplicates);
    }
}

internal sealed class SoakRecordingJobHandler(SoakJobTracker tracker) : IKernJobHandler<SoakRecordingJob>
{
    public Task HandleAsync(SoakRecordingJob job, CancellationToken cancellationToken) =>
        tracker.RecordAsync(job.SequenceId, cancellationToken);
}

internal sealed class ScheduledSoakHandler(SoakJobTracker tracker) : IKernJobHandler<ScheduledSoakJob>
{
    public Task HandleAsync(ScheduledSoakJob job, CancellationToken cancellationToken) =>
        tracker.RecordAsync(job.SequenceId, cancellationToken);
}

internal sealed class FlakyMailTransport(InMemoryMailTransport inner, int failuresBeforeSuccess) : IMailTransport
{
    private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _permanentFailures = new(StringComparer.Ordinal);

    public string TransportName => "flaky-in-memory";

    public void SetPermanentFailure(string subject) => _permanentFailures.TryAdd(subject, 0);

    public int GetAttemptCount(string subject) => _attempts.GetValueOrDefault(subject, 0);

    public Task<MailSendResult> SendAsync(KernMailMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int attempt = _attempts.AddOrUpdate(message.Subject, 1, static (_, existing) => existing + 1);
        if (_permanentFailures.ContainsKey(message.Subject) || attempt <= failuresBeforeSuccess)
        {
            throw new IOException($"Simulated transient SMTP failure on attempt {attempt}.");
        }

        return inner.SendAsync(message, cancellationToken);
    }
}
