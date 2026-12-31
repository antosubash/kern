using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Kern.Admin;
using Kern.Core;
using Kern.Core.Audit;
using Kern.Core.Audit.Commands;
using Kern.Core.Diagnostics;
using Kern.Data.Audit;
using Kern.Jobs;
using Kern.Jobs.Audit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class AuditTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Validator_CollectsAllStartupErrorsAtOnce()
    {
        KernAuditOptions options = new()
        {
            RetentionPeriod = TimeSpan.Zero,
            MaxMetadataEntries = 100,
            MaxMetadataValueLength = 0,
            PostgresConnectionString = "   ",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernAuditValidator.Validate(options));
        Assert.Equal(4, ex.Errors.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Task.Created")]
    [InlineData("task created")]
    [InlineData("task/created")]
    public void Redactor_RejectsInvalidAction(string badAction)
    {
        KernAuditOptions options = new();
        AuditEventInput input = new() { Action = badAction };

        Assert.Throws<ArgumentException>(() => KernAuditRedactor.ValidateAndRedact(input, options));
    }

    [Fact]
    public void Redactor_RejectsOversizedAction()
    {
        KernAuditOptions options = new();
        AuditEventInput input = new() { Action = new string('a', KernAuditRedactor.MaxActionLength + 1) };

        Assert.Throws<ArgumentException>(() => KernAuditRedactor.ValidateAndRedact(input, options));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("user_password")]
    [InlineData("clientSecret")]
    [InlineData("access_token")]
    [InlineData("api_key")]
    [InlineData("authorization")]
    [InlineData("session_cookie")]
    [InlineData("user_email")]
    [InlineData("phone_number")]
    [InlineData("connection_string")]
    [InlineData("totp_code")]
    public void Redactor_RejectsForbiddenMetadataKeys(string forbiddenKey)
    {
        KernAuditOptions options = new();
        AuditEventInput input = new()
        {
            Action = "auth.login",
            Metadata = new Dictionary<string, string> { [forbiddenKey] = "value" },
        };

        Assert.Throws<ArgumentException>(() => KernAuditRedactor.ValidateAndRedact(input, options));
    }

    [Fact]
    public void Redactor_RejectsTooManyEntriesOversizedValuesAndControlChars()
    {
        KernAuditOptions options = new()
        {
            MaxMetadataEntries = 2,
            MaxMetadataValueLength = 10,
        };

        Assert.Throws<ArgumentException>(() => KernAuditRedactor.ValidateAndRedact(
            new AuditEventInput
            {
                Action = "task.updated",
                Metadata = new Dictionary<string, string>
                {
                    ["a"] = "1",
                    ["b"] = "2",
                    ["c"] = "3",
                },
            },
            options));

        Assert.Throws<ArgumentException>(() => KernAuditRedactor.ValidateAndRedact(
            new AuditEventInput
            {
                Action = "task.updated",
                Metadata = new Dictionary<string, string>
                {
                    ["field"] = "12345678901",
                },
            },
            options));

        Assert.Throws<ArgumentException>(() => KernAuditRedactor.ValidateAndRedact(
            new AuditEventInput
            {
                Action = "task.updated",
                Metadata = new Dictionary<string, string>
                {
                    ["field"] = "bad\nvalue",
                },
            },
            options));
    }

    [Fact]
    public void Redactor_RejectsInvalidQueryBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => KernAuditRedactor.ValidateQuery(new AuditQuery { Limit = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernAuditRedactor.ValidateQuery(new AuditQuery { Limit = 501 }));
        Assert.Throws<ArgumentException>(() => KernAuditRedactor.ValidateQuery(new AuditQuery
        {
            From = _fixedNow,
            To = _fixedNow.AddMinutes(-1),
        }));
        Assert.Throws<ArgumentException>(() => KernAuditRedactor.ValidateQuery(new AuditQuery
        {
            ActorIdHash = "not-a-sha256-digest",
        }));
    }

    [Fact]
    public async Task RecordAsync_HashesIdentifiersAndEmitsRedactedTelemetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider time = new(_fixedNow);
        InMemoryAuditStore store = new(time);
        KernAuditLog auditLog = new(store, new KernAuditOptions(), time);

        ConcurrentQueue<Activity> activities = new();
        using ActivityListener activityListener = new()
        {
            ShouldListenTo = source => source.Name == KernDiagnostics.AuditName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);

        long counterTotal = 0;
        ConcurrentQueue<KeyValuePair<string, object?>[]> recordedTags = new();
        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == KernDiagnostics.AuditName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            Interlocked.Add(ref counterTotal, measurement);
            recordedTags.Enqueue(tags.ToArray());
        });
        meterListener.Start();

        AuditEvent recorded = await auditLog.RecordAsync(
            new AuditEventInput
            {
                Action = "task.deleted",
                ActorType = AuditActorType.User,
                ActorId = "user-secret-42",
                ResourceType = "task",
                ResourceId = "999",
                Outcome = AuditOutcome.Denied,
                Metadata = new Dictionary<string, string> { ["reason"] = "not_owner" },
            },
            ct);

        Assert.NotNull(recorded.ActorIdHash);
        Assert.Equal(64, recorded.ActorIdHash.Length);
        Assert.DoesNotContain("user-secret-42", recorded.ActorIdHash, StringComparison.Ordinal);
        Assert.NotNull(recorded.ResourceIdHash);
        Assert.Equal(64, recorded.ResourceIdHash.Length);
        Assert.DoesNotContain("999", recorded.ResourceIdHash, StringComparison.Ordinal);

        Assert.True(Interlocked.Read(ref counterTotal) >= 1);
        KeyValuePair<string, object?>[]? matchingTags = recordedTags
            .LastOrDefault(static t =>
                t.Length == 2
                && t.Any(static kv => kv.Key == "kern.audit.action" && string.Equals(kv.Value as string, "task.deleted", StringComparison.Ordinal))
                && t.Any(static kv => kv.Key == "kern.audit.outcome" && string.Equals(kv.Value as string, "denied", StringComparison.Ordinal)));
        Assert.NotNull(matchingTags);

        Activity? span = activities.LastOrDefault(static a =>
            a.OperationName == "kern.audit.record"
            && string.Equals(a.GetTagItem("kern.audit.action") as string, "task.deleted", StringComparison.Ordinal)
            && string.Equals(a.GetTagItem("kern.audit.outcome") as string, "denied", StringComparison.Ordinal));
        Assert.NotNull(span);
        Assert.DoesNotContain(span.TagObjects, t => t.Value?.ToString()?.Contains("user-secret-42", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task RecordBatchAsync_RejectsForbiddenMetadataAtomicallyWithoutPartialWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider time = new(_fixedNow);
        InMemoryAuditStore store = new(time);
        KernAuditLog auditLog = new(store, new KernAuditOptions(), time);

        await Assert.ThrowsAsync<ArgumentException>(() => auditLog.RecordBatchAsync(
            [
                new AuditEventInput { Action = "task.created" },
                new AuditEventInput
                {
                    Action = "task.updated",
                    Metadata = new Dictionary<string, string> { ["password"] = "secret" },
                },
            ],
            ct));

        IReadOnlyList<AuditEvent> stored = await auditLog.QueryAsync(cancellationToken: ct);
        Assert.Empty(stored);
    }

    [Fact]
    public async Task CliCommands_ListAndPruneEnforceStrictParsingAndForceFlag()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider time = new(_fixedNow);

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureServices = services => services.AddSingleton<TimeProvider>(time),
        };
        options.Packages.Add(new KernAuditPackage());

        await using var app = KernApp.Build([], options);
        IKernAuditLog auditLog = app.Services.GetRequiredService<IKernAuditLog>();

        await auditLog.RecordAsync(
            new AuditEventInput
            {
                Action = "task.created",
                ActorType = AuditActorType.User,
                ActorId = "alice-private-id",
                ResourceType = "task",
                ResourceId = "10",
                Outcome = AuditOutcome.Success,
            },
            ct);

        time.Advance(TimeSpan.FromDays(100));

        await auditLog.RecordAsync(
            new AuditEventInput
            {
                Action = "task.deleted",
                ActorType = AuditActorType.User,
                ActorId = "bob-private-id",
                ResourceType = "task",
                ResourceId = "11",
                Outcome = AuditOutcome.Denied,
            },
            ct);

        AuditListCommand listCmd = new();
        TestConsole listConsole = new();
        int listExit = await listCmd.ExecuteAsync(
            new KernCommandContext(app, ["--outcome", "denied", "--limit", "10"], listConsole, [], time, options),
            ct);
        Assert.Equal(0, listExit);
        Assert.Contains("task.deleted", listConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("task.created", listConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("bob-private-id", listConsole.Output, StringComparison.Ordinal);

        // Unknown flag rejected loudly (Rule 11).
        TestConsole badListConsole = new();
        Assert.Equal(1, await listCmd.ExecuteAsync(new KernCommandContext(app, ["--bogus"], badListConsole, [], time, options), ct));

        // Prune refuses without --force.
        AuditPruneCommand pruneCmd = new();
        TestConsole noForceConsole = new();
        Assert.Equal(1, await pruneCmd.ExecuteAsync(new KernCommandContext(app, ["--older-than", "30d"], noForceConsole, [], time, options), ct));
        Assert.Contains("--force", noForceConsole.Output, StringComparison.Ordinal);

        // Prune with --force deletes the 100-day-old event and keeps the recent one.
        TestConsole forceConsole = new();
        Assert.Equal(0, await pruneCmd.ExecuteAsync(new KernCommandContext(app, ["--older-than", "30d", "--force"], forceConsole, [], time, options), ct));
        Assert.Contains("Pruned 1", forceConsole.Output, StringComparison.Ordinal);

        IReadOnlyList<AuditEvent> remaining = await auditLog.QueryAsync(cancellationToken: ct);
        Assert.Single(remaining);
        Assert.Equal("task.deleted", remaining[0].Action);

        // Invalid duration rejected.
        TestConsole badPruneConsole = new();
        Assert.Equal(1, await pruneCmd.ExecuteAsync(new KernCommandContext(app, ["--older-than", "-5d", "--force"], badPruneConsole, [], time, options), ct));
    }

    [Fact]
    public async Task AuditPruneJob_PrunesExpiredEvents()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider time = new(_fixedNow);
        InMemoryAuditStore store = new(time);
        KernAuditLog auditLog = new(store, new KernAuditOptions(), time);

        await auditLog.RecordAsync(new AuditEventInput { Action = "task.created" }, ct);
        time.Advance(TimeSpan.FromDays(40));
        await auditLog.RecordAsync(new AuditEventInput { Action = "task.updated" }, ct);

        AuditPruneJobHandler handler = new(auditLog);
        await handler.HandleAsync(new AuditPruneJob(RetentionDays: 30), ct);

        IReadOnlyList<AuditEvent> remaining = await auditLog.QueryAsync(cancellationToken: ct);
        Assert.Single(remaining);
        Assert.Equal("task.updated", remaining[0].Action);

        KernJobsOptions jobsOptions = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => jobsOptions.ScheduleAuditPrune(retentionDays: 0));
    }

    [Fact]
    public async Task AdminSnapshot_IncludesRedactedAuditStatsAndRecentEvents()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider time = new(_fixedNow);

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddAuthorizationBuilder()
                    .AddPolicy("Ops", static policy => policy.RequireAssertion(static _ => true));
            },
        };
        options.Packages.Add(new KernAuditPackage());
        options.Packages.Add(new KernAdminPackage(static admin => admin.AuthorizationPolicy = "Ops"));

        await using var app = KernApp.Build([], options);
        IKernAuditLog auditLog = app.Services.GetRequiredService<IKernAuditLog>();
        await auditLog.RecordAsync(
            new AuditEventInput
            {
                Action = "task.created",
                ActorType = AuditActorType.User,
                ActorId = "sensitive-user-id",
                ResourceType = "task",
                ResourceId = "42",
                Outcome = AuditOutcome.Denied,
            },
            ct);

        using IServiceScope scope = app.Services.CreateScope();
        KernAdminSnapshotService snapshotService = scope.ServiceProvider.GetRequiredService<KernAdminSnapshotService>();
        AdminDashboardSnapshot snapshot = await snapshotService.CaptureAsync(ct);

        Assert.NotNull(snapshot.Audit);
        Assert.True(snapshot.Audit.Available);
        Assert.Equal("in-memory", snapshot.Audit.DriverName);
        Assert.Equal(1, snapshot.Audit.TotalCount);
        Assert.Equal(1, snapshot.Audit.Last24HoursCount);
        Assert.Equal(1, snapshot.Audit.DeniedLast24HoursCount);
        Assert.Single(snapshot.Audit.RecentEvents);
        Assert.Equal("task.created", snapshot.Audit.RecentEvents[0].Action);
        Assert.DoesNotContain("sensitive-user-id", snapshot.Audit.RecentEvents[0].Actor, StringComparison.Ordinal);
    }
}
