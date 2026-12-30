using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using Kern.AI;
using Kern.AI.Testing;
using Kern.AI.Workflows;
using Kern.Auth;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Jobs;
using Kern.Jobs.Worker;
using Kern.Jobs.Workflows;
using Kern.Observability;
using Kern.Realtime;
using Kern.Realtime.Drivers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;
using Spectre.Console.Testing;

namespace Kern.Tests;

[CollectionDefinition("Observability", DisableParallelization = true)]
public sealed class ObservabilityCollectionDefinition;

[Collection("Observability")]
public sealed class ObservabilityTests
{
    private const string _otlpEnvVar = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan[] _zeroBackoff = [TimeSpan.Zero];
    private static readonly string[] _telemetryInfoArgs = ["telemetry:info"];

    [Theory]
    [InlineData("users:42", "users")]
    [InlineData("workflows:abc", "workflows")]
    [InlineData("tasks", "tasks")]
    [InlineData("", "")]
    public void GetChannelPrefix_StripsDynamicIdentifiers(string channel, string expected) =>
        Assert.Equal(expected, KernDiagnostics.GetChannelPrefix(channel));

    [Fact]
    public void Validator_RejectsInvalidOptionsAndAggregatesErrors()
    {
        KernObservabilityOptions blankOptions = new()
        {
            ServiceName = "   ",
            UseEnvironmentOtlpEndpoint = false,
            OtlpEndpoint = new Uri("https://secret_user:secret_pass@otel.example:4317"),
        };
        blankOptions.AddSource("9invalid-source");
        blankOptions.AddMeter("bad meter!");
        blankOptions.ExcludePath("health");
        blankOptions.ExcludePath("/metrics?token=1");

        KernStartupException blankEx = Assert.Throws<KernStartupException>(
            () => KernObservabilityValidator.Validate(blankOptions));

        Assert.Contains(blankEx.Errors, static e => e.Contains("ServiceName", StringComparison.Ordinal));
        Assert.Contains(blankEx.Errors, static e => e.Contains("userinfo", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(blankEx.Errors, static e => e.Contains("AdditionalSources[0]", StringComparison.Ordinal));
        Assert.Contains(blankEx.Errors, static e => e.Contains("AdditionalMeters[0]", StringComparison.Ordinal));
        Assert.Contains(blankEx.Errors, static e => e.Contains("ExcludedPaths[1]", StringComparison.Ordinal) && e.Contains("'/'", StringComparison.Ordinal));
        Assert.Contains(blankEx.Errors, static e => e.Contains("ExcludedPaths[2]", StringComparison.Ordinal) && e.Contains("'?'", StringComparison.Ordinal));
        Assert.DoesNotContain("secret_user", blankEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret_pass", blankEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pass", blankEx.Message, StringComparison.OrdinalIgnoreCase);

        KernObservabilityOptions invalidCharsAndScheme = new()
        {
            ServiceName = "bad service!",
            UseEnvironmentOtlpEndpoint = false,
            OtlpEndpoint = new Uri("ftp://otel.example:4317"),
        };

        KernStartupException schemeEx = Assert.Throws<KernStartupException>(
            () => KernObservabilityValidator.Validate(invalidCharsAndScheme));

        Assert.Contains(schemeEx.Errors, static e => e.Contains("ServiceName", StringComparison.Ordinal));
        Assert.Contains(schemeEx.Errors, static e => e.Contains("OtlpEndpoint", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_AcceptsValidOptionsAndEnvironmentVariable()
    {
        KernObservabilityOptions explicitOptions = new()
        {
            ServiceName = "kern-playground",
            ServiceVersion = "1.2.3",
            OtlpEndpoint = new Uri("https://otel.example:4317"),
            OtlpProtocol = OtlpExportProtocol.Grpc,
        };
        explicitOptions.AddSource("MyApp.Worker");
        explicitOptions.AddMeter("MyApp.Metrics");
        explicitOptions.ExcludePath("/healthz");
        KernObservabilityValidator.Validate(explicitOptions);

        string? previous = Environment.GetEnvironmentVariable(_otlpEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(_otlpEnvVar, "https://env-otel.example:4317");
            KernObservabilityValidator.Validate(new KernObservabilityOptions { ServiceName = "env-service" });

            Environment.SetEnvironmentVariable(_otlpEnvVar, "https://env_user:env_pass@env-otel.example:4317");
            KernStartupException envEx = Assert.Throws<KernStartupException>(
                () => KernObservabilityValidator.Validate(new KernObservabilityOptions { ServiceName = "env-service" }));
            Assert.Contains(envEx.Errors, static e => e.Contains(_otlpEnvVar, StringComparison.Ordinal));
            Assert.DoesNotContain("env_user", envEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("env_pass", envEx.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(_otlpEnvVar, previous);
        }
    }

    [Fact]
    public async Task KernObservabilityPackage_ExportsSpansToCustomProcessorAndFiltersHealthPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ConcurrentQueue<Activity> exported = new();

        KernOptions options = new()
        {
            AppName = "Kern Observability Test",
            HealthPath = "/up",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernObservabilityPackage(otel =>
        {
            otel.ServiceName = "kern-obs-test";
            otel.UseEnvironmentOtlpEndpoint = false;
            otel.EnableLogging = false;
            otel.ConfigureTracing = tracing => tracing.AddProcessor(
                new SimpleActivityExportProcessor(new InMemoryActivityExporter(exported)));
        }));
        options.Routes.Api = static api =>
            api.MapGet("/ping", static () =>
            {
                using Activity? child = KernDiagnostics.JobsSource.StartActivity("obs.test.child");
                return Results.Ok(new { ok = true });
            });

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage healthResponse = await client.GetAsync(new Uri("/up", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);

        using HttpResponseMessage pingResponse = await client.GetAsync(new Uri("/api/ping", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, pingResponse.StatusCode);

        TracerProvider? tracerProvider = app.Services.GetService<TracerProvider>();
        Assert.NotNull(tracerProvider);
        for (int attempt = 0; attempt < 100; attempt++)
        {
            _ = tracerProvider.ForceFlush();
            if (exported.Any(static a => HasPath(a, "/api/ping"))
                && exported.Any(static a => string.Equals(a.DisplayName, "obs.test.child", StringComparison.Ordinal)))
            {
                break;
            }

            await Task.Delay(20, ct);
        }

        await app.StopAsync(ct);

        Activity[] spans = [.. exported];
        Assert.True(spans.Any(static a => HasPath(a, "/api/ping")), $"Spans ({spans.Length}): [{string.Join(", ", spans.Select(static s => $"{s.Source.Name}:{s.DisplayName}"))}]");
        Assert.Contains(spans, static a => string.Equals(a.DisplayName, "obs.test.child", StringComparison.Ordinal));
        Assert.DoesNotContain(spans, static a => HasPath(a, "/up"));
    }

    [Fact]
    public async Task TelemetryInfoCommand_PrintsConfigurationAndRedactsEndpointQuery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using TestConsole console = new();
        console.Width(200);

        KernOptions options = new()
        {
            AppName = "Kern Telemetry CLI Test",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
        };
        options.Packages.Add(new KernObservabilityPackage(static otel =>
        {
            otel.ServiceName = "cli-obs-app";
            otel.UseEnvironmentOtlpEndpoint = false;
            otel.EnableLogging = false;
            otel.OtlpEndpoint = new Uri("https://otel.internal:4317/v1/traces?api_key=supersecret");
        }));

        int exitCode = await KernApp.RunAsync(_telemetryInfoArgs, options, ct);
        Assert.Equal(0, exitCode);
        Assert.Contains("https://otel.internal:4317", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("api_key", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("/v1/traces", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealtimeBroadcaster_EmitsRedactedActivityAndMetric()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string secretUserId = "secret-user-999";
        const string secretToken = "sk_secret_token";

        using TelemetryCapture capture = new(KernDiagnostics.RealtimeName);
        await using InMemoryRealtimeBackplane backplane = new();
        KernBroadcaster broadcaster = new(backplane, new FakeTimeProvider(_fixedNow));

        await broadcaster.BroadcastAsync(
            $"users:{secretUserId}",
            "notify",
            new { token = secretToken },
            ct);

        Activity activity = Assert.Single(
            capture.Activities,
            static a => string.Equals(a.OperationName, "kern.realtime.broadcast", StringComparison.Ordinal)
                        && string.Equals(GetTagString(a, "kern.realtime.event"), "notify", StringComparison.Ordinal));

        Assert.Equal("users", GetTagString(activity, "kern.realtime.channel_prefix"));
        Assert.Equal("notify", GetTagString(activity, "kern.realtime.event"));
        AssertTagsExclude(activity, secretUserId, secretToken);

        CapturedMeasurement<long> metric = Assert.Single(
            capture.LongMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.realtime.broadcasts", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.realtime.event"), "notify", StringComparison.Ordinal));
        Assert.Equal(1, metric.Value);
        Assert.Equal("users", GetTagString(metric.Tags, "kern.realtime.channel_prefix"));
        AssertTagsExclude(metric.Tags, secretUserId, secretToken);
    }

    [Fact]
    public async Task QueueWorker_EmitsRedactedActivityAndMetrics()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string jobName = "obs.queue.secret";
        const string secretPayload = "JOB_SECRET_PAYLOAD_991";

        using TelemetryCapture capture = new(KernDiagnostics.JobsName);
        ServiceCollection services = CreateBaseServices(new FakeTimeProvider(_fixedNow));
        services.AddKernJobs(static jobs => jobs.RegisterJob<SecretObsJob, SecretObsJobHandler>(name: jobName));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernQueue queue = provider.GetRequiredService<IKernQueue>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        _ = await queue.DispatchAsync(new SecretObsJob(secretPayload), cancellationToken: ct);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));

        Activity activity = Assert.Single(
            capture.Activities,
            static a => string.Equals(a.OperationName, "kern.job.execute", StringComparison.Ordinal)
                        && string.Equals(GetTagString(a, "kern.job.type"), jobName, StringComparison.Ordinal));
        Assert.Equal("succeeded", GetTagString(activity, "kern.job.outcome"));
        AssertTagsExclude(activity, secretPayload);

        CapturedMeasurement<long> countMetric = Assert.Single(
            capture.LongMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.jobs.executed", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.job.type"), jobName, StringComparison.Ordinal));
        Assert.Equal(1, countMetric.Value);
        Assert.Equal("succeeded", GetTagString(countMetric.Tags, "kern.job.outcome"));
        AssertTagsExclude(countMetric.Tags, secretPayload);

        CapturedMeasurement<double> durationMetric = Assert.Single(
            capture.DoubleMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.job.duration", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.job.type"), jobName, StringComparison.Ordinal));
        Assert.True(durationMetric.Value >= 0);
        AssertTagsExclude(durationMetric.Tags, secretPayload);
    }

    [Fact]
    public async Task WorkflowHandler_EmitsRedactedActivityAndMetrics()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string workflowName = "obs.workflow.secret";
        const string secretInput = "WF_SECRET_INPUT_882";

        using TelemetryCapture capture = new(KernDiagnostics.WorkflowsName);
        ServiceCollection services = CreateBaseServices(new FakeTimeProvider(_fixedNow));
        services.AddKernJobs(static jobs =>
            jobs.RegisterWorkflow<SecretObsWorkflow, SecretObsWorkflowHandler>(
                name: workflowName,
                static wf => wf.Backoff = _zeroBackoff));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernWorkflowEngine engine = provider.GetRequiredService<IKernWorkflowEngine>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        WorkflowStartResult started = await engine.StartAsync(new SecretObsWorkflow(secretInput), cancellationToken: ct);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(WorkflowStatus.Completed, (await engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);

        Activity activity = Assert.Single(
            capture.Activities,
            static a => string.Equals(a.OperationName, "kern.workflow.advance", StringComparison.Ordinal)
                        && string.Equals(GetTagString(a, "kern.workflow.name"), workflowName, StringComparison.Ordinal));
        Assert.Equal("completed", GetTagString(activity, "kern.workflow.outcome"));
        AssertTagsExclude(activity, secretInput);

        CapturedMeasurement<long> countMetric = Assert.Single(
            capture.LongMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.workflows.advanced", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.workflow.name"), workflowName, StringComparison.Ordinal));
        Assert.Equal(1, countMetric.Value);
        Assert.Equal("completed", GetTagString(countMetric.Tags, "kern.workflow.outcome"));
        AssertTagsExclude(countMetric.Tags, secretInput);

        CapturedMeasurement<double> durationMetric = Assert.Single(
            capture.DoubleMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.workflow.duration", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.workflow.name"), workflowName, StringComparison.Ordinal));
        Assert.True(durationMetric.Value >= 0);
        AssertTagsExclude(durationMetric.Tags, secretInput);
    }

    [Fact]
    public async Task AuthSessionManager_EmitsRedactedActivityAndMetric()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string secretUserId = "SECRET_USER_ID_773";
        const string secretEmail = "secret.user@example.invalid";

        using TelemetryCapture capture = new(KernDiagnostics.AuthName);
        ServiceCollection services = CreateBaseServices(new FakeTimeProvider(_fixedNow));
        services.AddKernAuth(static _ => { });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernSessionManager sessionManager = provider.GetRequiredService<IKernSessionManager>();

        DefaultHttpContext httpContext = new() { RequestServices = provider };
        ClaimsPrincipal principal = new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, secretUserId),
                new Claim(ClaimTypes.Email, secretEmail),
            ],
            KernAuthDefaults.AuthenticationScheme));

        Guid sessionId = await sessionManager.SignInAsync(httpContext, principal, cancellationToken: ct);
        string sessionIdText = sessionId.ToString("D", CultureInfo.InvariantCulture);
        Assert.True(await sessionManager.RevokeSessionAsync(sessionId, ct));

        Activity signIn = Assert.Single(
            capture.Activities,
            static a => string.Equals(a.OperationName, "kern.auth.sign_in", StringComparison.Ordinal));
        KeyValuePair<string, object?> signInTag = Assert.Single(signIn.TagObjects);
        Assert.Equal("kern.auth.action", signInTag.Key);
        Assert.Equal("sign_in", signInTag.Value);
        AssertTagsExclude(signIn, secretUserId, secretEmail, sessionIdText);

        Activity revoke = Assert.Single(
            capture.Activities,
            static a => string.Equals(a.OperationName, "kern.auth.revoke_session", StringComparison.Ordinal));
        KeyValuePair<string, object?> revokeTag = Assert.Single(revoke.TagObjects);
        Assert.Equal("kern.auth.action", revokeTag.Key);
        Assert.Equal("revoke_session", revokeTag.Value);
        AssertTagsExclude(revoke, secretUserId, secretEmail, sessionIdText);

        CapturedMeasurement<long> signInMetric = Assert.Single(
            capture.LongMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.auth.events", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.auth.action"), "sign_in", StringComparison.Ordinal));
        Assert.Single(signInMetric.Tags);
        Assert.Equal(1, signInMetric.Value);

        CapturedMeasurement<long> revokeMetric = Assert.Single(
            capture.LongMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.auth.events", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.auth.action"), "revoke_session", StringComparison.Ordinal));
        Assert.Single(revokeMetric.Tags);
        Assert.Equal(1, revokeMetric.Value);
    }

    [Fact]
    public async Task DurableAgentTurn_EmitsRedactedActivityAndMetrics()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string agentName = "obs.agent.secret";
        const string secretPrompt = "SECRET_AGENT_PROMPT_554";
        const string secretResponse = "SECRET_MODEL_RESPONSE_665";

        using TelemetryCapture capture = new(KernDiagnostics.AIName);
        using ScriptedChatClient chatClient = new();
        chatClient.EnqueueText(secretResponse);

        ServiceCollection services = CreateBaseServices(new FakeTimeProvider(_fixedNow));
        services.AddKernAI(ai => ai.RegisterAgent(agentName, sp =>
            chatClient.AsAIAgent(
                instructions: "Reply concisely.",
                name: agentName,
                tools: [],
                loggerFactory: NullLoggerFactory.Instance,
                services: sp)));
        services.AddKernJobs(static jobs =>
            jobs.RegisterWorkflow<SecretAgentWorkflow, SecretAgentWorkflowHandler>(
                name: "obs.workflow.agent",
                static wf => wf.Backoff = _zeroBackoff));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernWorkflowEngine engine = provider.GetRequiredService<IKernWorkflowEngine>();
        KernQueueWorker worker = provider.GetRequiredService<KernQueueWorker>();

        WorkflowStartResult started = await engine.StartAsync(new SecretAgentWorkflow(agentName, secretPrompt), cancellationToken: ct);
        Assert.Equal(1, await worker.ProcessOnceAsync(cancellationToken: ct));
        Assert.Equal(WorkflowStatus.Completed, (await engine.GetDetailsAsync(started.RunId, ct))!.Run.Status);

        Activity activity = Assert.Single(
            capture.Activities,
            static a => string.Equals(a.OperationName, "kern.ai.turn", StringComparison.Ordinal)
                        && string.Equals(GetTagString(a, "kern.ai.agent"), agentName, StringComparison.Ordinal));
        Assert.Equal("completed", GetTagString(activity, "kern.ai.outcome"));
        AssertTagsExclude(activity, secretPrompt, secretResponse);

        CapturedMeasurement<long> countMetric = Assert.Single(
            capture.LongMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.ai.turns", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.ai.agent"), agentName, StringComparison.Ordinal));
        Assert.Equal(1, countMetric.Value);
        Assert.Equal("completed", GetTagString(countMetric.Tags, "kern.ai.outcome"));
        AssertTagsExclude(countMetric.Tags, secretPrompt, secretResponse);

        CapturedMeasurement<double> durationMetric = Assert.Single(
            capture.DoubleMeasurements,
            static m => string.Equals(m.InstrumentName, "kern.ai.turn.duration", StringComparison.Ordinal)
                        && string.Equals(GetTagString(m.Tags, "kern.ai.agent"), agentName, StringComparison.Ordinal));
        Assert.True(durationMetric.Value >= 0);
        AssertTagsExclude(durationMetric.Tags, secretPrompt, secretResponse);
    }

    private static ServiceCollection CreateBaseServices(TimeProvider timeProvider)
    {
        ServiceCollection services = new();
        services.AddSingleton(timeProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        return services;
    }

    private static bool HasPath(Activity activity, string expectedPath)
    {
        string? urlPath = GetTagString(activity, "url.path");
        string? route = GetTagString(activity, "http.route");
        return string.Equals(urlPath, expectedPath, StringComparison.Ordinal)
               || string.Equals(route, expectedPath, StringComparison.Ordinal)
               || activity.DisplayName.Contains(expectedPath, StringComparison.Ordinal);
    }

    private static string? GetTagString(Activity activity, string key)
    {
        foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
        {
            if (string.Equals(tag.Key, key, StringComparison.Ordinal))
            {
                return Convert.ToString(tag.Value, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static string? GetTagString(IReadOnlyList<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (string.Equals(tag.Key, key, StringComparison.Ordinal))
            {
                return Convert.ToString(tag.Value, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static void AssertTagsExclude(Activity activity, params string[] forbidden) =>
        AssertTagsExclude([.. activity.TagObjects], forbidden);

    private static void AssertTagsExclude(IReadOnlyList<KeyValuePair<string, object?>> tags, params string[] forbidden)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            string value = Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? string.Empty;
            foreach (string secret in forbidden)
            {
                Assert.DoesNotContain(secret, tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(secret, value, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private sealed record SecretObsJob(string Payload) : IKernJob;

    private sealed class SecretObsJobHandler : IKernJobHandler<SecretObsJob>
    {
        public Task HandleAsync(SecretObsJob job, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record SecretObsWorkflow(string Input) : IKernWorkflow;

    private sealed class SecretObsWorkflowHandler : IKernWorkflowHandler<SecretObsWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, SecretObsWorkflow workflow, CancellationToken ct) =>
            _ = await run.StepAsync("obs.step", _ => Task.FromResult(workflow.Input.Length), ct);
    }

    private sealed record SecretAgentWorkflow(string AgentName, string Prompt) : IKernWorkflow;

    private sealed class SecretAgentWorkflowHandler(IServiceProvider services) : IKernWorkflowHandler<SecretAgentWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, SecretAgentWorkflow workflow, CancellationToken ct) =>
            _ = await run.RunAgentAsync(services, workflow.AgentName, workflow.Prompt, cancellationToken: ct);
    }

    private sealed record CapturedMeasurement<T>(string InstrumentName, T Value, KeyValuePair<string, object?>[] Tags);

    private sealed class TelemetryCapture : IDisposable
    {
        private readonly ActivityListener _activityListener;
        private readonly MeterListener _meterListener;

        public TelemetryCapture(string sourceAndMeterName)
        {
            _activityListener = new ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, sourceAndMeterName, StringComparison.Ordinal),
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Activities.Enqueue,
            };
            ActivitySource.AddActivityListener(_activityListener);

            _meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (string.Equals(instrument.Meter.Name, sourceAndMeterName, StringComparison.Ordinal))
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };
            _meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
                LongMeasurements.Enqueue(new CapturedMeasurement<long>(instrument.Name, measurement, tags.ToArray())));
            _meterListener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
                DoubleMeasurements.Enqueue(new CapturedMeasurement<double>(instrument.Name, measurement, tags.ToArray())));
            _meterListener.Start();
        }

        public ConcurrentQueue<Activity> Activities { get; } = new();

        public ConcurrentQueue<CapturedMeasurement<long>> LongMeasurements { get; } = new();

        public ConcurrentQueue<CapturedMeasurement<double>> DoubleMeasurements { get; } = new();

        public void Dispose()
        {
            _activityListener.Dispose();
            _meterListener.Dispose();
        }
    }

    private sealed class InMemoryActivityExporter(ConcurrentQueue<Activity> exported) : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (Activity activity in batch)
            {
                exported.Enqueue(activity);
            }

            return ExportResult.Success;
        }
    }
}
