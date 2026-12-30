using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Jobs.Worker;
using Kern.Jobs.Workflows;
using Kern.Playground.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class WorkflowValidationAndCliTests
{
    private const string _secretSentinel = "SuperSecretPass123!";
    private const string _inputSecretSentinel = "SensitiveWorkflowInput456!";
    private const string _stepSecretSentinel = "SensitiveStepOutput789!";
    private const string _tokenSecretSentinel = "SensitiveTokenPayload321!";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan[] _negativeBackoff = [TimeSpan.FromSeconds(-1)];
    private static readonly string[] _listArgs = ["workflow:list"];
    private static readonly string[] _listWaitingArgs = ["workflow:list", "--status", "waiting", "--limit", "5"];

    [Fact]
    public void Validator_CollectsAllWorkflowStartupErrorsWithoutLeakingSecret()
    {
        KernJobsOptions options = new()
        {
            PostgresConnectionString = $"Host=127.0.0.1;Password={_secretSentinel};InvalidSyntaxNoEquals",
        };

        options.Jobs.Add(new KernJobRegistration(
            "kern.workflow.advance",
            typeof(ReservedJob),
            typeof(ReservedJobHandler),
            new KernJobOptions()));

        options.Workflows.Add(new KernWorkflowRegistration(
            "Bad Workflow",
            typeof(SampleWorkflow),
            null!,
            new KernWorkflowOptions
            {
                Queue = "Bad Queue",
                MaxAttempts = 0,
                Lease = TimeSpan.Zero,
                Backoff = _negativeBackoff,
            }));

        options.Workflows.Add(new KernWorkflowRegistration(
            "dup.workflow",
            typeof(SampleWorkflow),
            typeof(SampleWorkflowHandler),
            new KernWorkflowOptions()));

        options.Workflows.Add(new KernWorkflowRegistration(
            "dup.workflow",
            typeof(SecondWorkflow),
            typeof(SecondWorkflowHandler),
            new KernWorkflowOptions()));

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernJobsValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("ConnectionString is not a valid Npgsql connection string", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("kern.workflow.advance", StringComparison.Ordinal) && e.Contains("reserved", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Workflows[0].Name", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Workflows[0].HandlerType", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Workflows[0].Options.Queue", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Workflows[0].Options.MaxAttempts", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Workflows[0].Options.Lease", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Workflows[0].Options.Backoff[0]", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Workflows[1].WorkflowType", StringComparison.Ordinal) && e.Contains("more than once", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Workflows[2].Name", StringComparison.Ordinal) && e.Contains("duplicated", StringComparison.Ordinal));

        Assert.DoesNotContain(_secretSentinel, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(exception.Errors, static e => e.Contains(_secretSentinel, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkflowEngine_RejectsBadInputs()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKernJobs(static jobs =>
        {
            jobs.RegisterWorkflow<SampleWorkflow, SampleWorkflowHandler>(name: "sample.workflow");
        });
        await using ServiceProvider provider = services.BuildServiceProvider();

        IKernWorkflowEngine engine = provider.GetRequiredService<IKernWorkflowEngine>();

        string[] invalidTokenIds = ["", "   ", "too-short", "invalid token with spaces", new string('a', 129)];
        foreach (string tokenId in invalidTokenIds)
        {
            await Assert.ThrowsAsync<ArgumentException>(
                () => engine.ResolveTokenAsync(tokenId, new TokenPayload("ok"), cancellationToken));
        }

        string[] invalidQueues = ["", "   ", "Bad Queue", "1queue"];
        foreach (string queue in invalidQueues)
        {
            await Assert.ThrowsAsync<ArgumentException>(
                () => engine.StartAsync(
                    new SampleWorkflow("hello"),
                    new WorkflowStartOptions { Queue = queue },
                    cancellationToken));
        }

        string[] invalidDedupKeys = ["", "   "];
        foreach (string dedupKey in invalidDedupKeys)
        {
            await Assert.ThrowsAsync<ArgumentException>(
                () => engine.StartAsync(
                    new SampleWorkflow("hello"),
                    new WorkflowStartOptions { DeduplicationKey = dedupKey },
                    cancellationToken));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => engine.ListRunsAsync(limit: 0, cancellationToken: cancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => engine.ListRunsAsync(limit: 501, cancellationToken: cancellationToken));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.StartAsync(new UnregisteredWorkflow("nope"), cancellationToken: cancellationToken));
    }

    [Fact]
    public async Task WorkflowCommands_ListStatusAndCancelLifecycle()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryQueueDriver driver = new(clock);
        InMemoryWorkflowStore store = new(clock);

        using (TestConsole emptyConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _listArgs,
                CreateCommandOptions(driver, store, clock, emptyConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("No workflow runs found.", emptyConsole.Output, StringComparison.Ordinal);
        }

        // Seed a workflow run with secret sentinels in input, step output, and token payload.
        ServiceCollection seedServices = new();
        seedServices.AddSingleton<TimeProvider>(clock);
        seedServices.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        seedServices.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        seedServices.AddKernJobs(static jobs =>
        {
            jobs.RegisterWorkflow<SampleWorkflow, SampleWorkflowHandler>(name: "sample.workflow");
        });
        seedServices.AddSingleton<IQueueDriver>(driver);
        seedServices.AddSingleton<IWorkflowStore>(store);
        await using ServiceProvider seedProvider = seedServices.BuildServiceProvider();

        IKernWorkflowEngine seedEngine = seedProvider.GetRequiredService<IKernWorkflowEngine>();
        KernQueueWorker seedWorker = seedProvider.GetRequiredService<KernQueueWorker>();

        WorkflowStartResult started = await seedEngine.StartAsync(
            new SampleWorkflow(_inputSecretSentinel),
            cancellationToken: cancellationToken);
        Assert.Equal(1, await seedWorker.ProcessOnceAsync(cancellationToken: cancellationToken));

        WorkflowRunDetails? waitingDetails = await seedEngine.GetDetailsAsync(started.RunId, cancellationToken);
        Assert.NotNull(waitingDetails);
        Assert.Equal(WorkflowStatus.Waiting, waitingDetails.Run.Status);
        string tokenId = Assert.Single(waitingDetails.Tokens).TokenId;
        string runIdText = started.RunId.ToString("D", CultureInfo.InvariantCulture);

        using (TestConsole listConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _listWaitingArgs,
                CreateCommandOptions(driver, store, clock, listConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains(runIdText, listConsole.Output, StringComparison.Ordinal);
            Assert.Contains("sample.workflow", listConsole.Output, StringComparison.Ordinal);
            Assert.Contains("Waiting", listConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole statusConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["workflow:status", runIdText],
                CreateCommandOptions(driver, store, clock, statusConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains(runIdText, statusConsole.Output, StringComparison.Ordinal);
            Assert.Contains("Waiting", statusConsole.Output, StringComparison.Ordinal);
            Assert.Contains("capture.secret", statusConsole.Output, StringComparison.Ordinal);
            Assert.Contains(tokenId, statusConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_inputSecretSentinel, statusConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_stepSecretSentinel, statusConsole.Output, StringComparison.Ordinal);
        }

        // Resolve token with secret payload and verify workflow:status still never prints payload contents.
        WorkflowTokenResolveResult resolved = await seedEngine.ResolveTokenAsync(
            tokenId,
            new TokenPayload(_tokenSecretSentinel),
            cancellationToken);
        Assert.True(resolved.Resolved);

        using (TestConsole resolvedStatusConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["workflow:status", runIdText],
                CreateCommandOptions(driver, store, clock, resolvedStatusConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("resolved", resolvedStatusConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_inputSecretSentinel, resolvedStatusConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_stepSecretSentinel, resolvedStatusConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_tokenSecretSentinel, resolvedStatusConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole cancelConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["workflow:cancel", runIdText],
                CreateCommandOptions(driver, store, clock, cancelConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("Cancelled workflow run", cancelConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole cancelAgainConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["workflow:cancel", runIdText],
                CreateCommandOptions(driver, store, clock, cancelAgainConsole),
                cancellationToken);

            Assert.Equal(1, exitCode);
        }

        string missingRunId = Guid.CreateVersion7().ToString("D", CultureInfo.InvariantCulture);
        using (TestConsole missingStatusConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["workflow:status", missingRunId],
                CreateCommandOptions(driver, store, clock, missingStatusConsole),
                cancellationToken);

            Assert.Equal(1, exitCode);
        }

        using (TestConsole missingCancelConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["workflow:cancel", missingRunId],
                CreateCommandOptions(driver, store, clock, missingCancelConsole),
                cancellationToken);

            Assert.Equal(1, exitCode);
        }
    }

    [Theory]
    [InlineData("workflow:list", "--unknown", null)]
    [InlineData("workflow:list", "--status", "not-a-status")]
    [InlineData("workflow:list", "--status", "0")]
    [InlineData("workflow:list", "--status", null)]
    [InlineData("workflow:list", "--limit", "0")]
    [InlineData("workflow:list", "--limit", "501")]
    [InlineData("workflow:list", "--limit", "abc")]
    [InlineData("workflow:list", "--limit", null)]
    [InlineData("workflow:status", null, null)]
    [InlineData("workflow:status", "not-a-guid", null)]
    [InlineData("workflow:status", "--unknown", null)]
    [InlineData("workflow:status", "11111111-1111-1111-1111-111111111111", "extra")]
    [InlineData("workflow:cancel", null, null)]
    [InlineData("workflow:cancel", "not-a-guid", null)]
    [InlineData("workflow:cancel", "--unknown", null)]
    [InlineData("workflow:cancel", "11111111-1111-1111-1111-111111111111", "extra")]
    public async Task WorkflowCommands_InvalidFlagsOrArguments_ExitOne(
        string command,
        string? arg1,
        string? arg2)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryQueueDriver driver = new(clock);
        InMemoryWorkflowStore store = new(clock);

        List<string> args = [command];
        if (arg1 is not null)
        {
            args.Add(arg1);
        }

        if (arg2 is not null)
        {
            args.Add(arg2);
        }

        using TestConsole console = CreateConsole();
        int exitCode = await KernApp.RunAsync(
            [.. args],
            CreateCommandOptions(driver, store, clock, console),
            cancellationToken);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task Playground_ApprovalWorkflow_EndToEnd()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        string uniqueTitle = $"Approval task {Guid.NewGuid():N}"[..28];
        using HttpResponseMessage createTaskResponse = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new CreateTaskRequest { Title = uniqueTitle, Notes = "Needs approval" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.Created, createTaskResponse.StatusCode);
        TaskItem? createdTask = await createTaskResponse.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
        Assert.NotNull(createdTask);

        using HttpResponseMessage startResponse = await client.PostAsync(
            new Uri($"/api/tasks/{createdTask.Id}/approval", UriKind.Relative),
            content: null,
            cancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, startResponse.StatusCode);
        using JsonDocument startDoc = JsonDocument.Parse(await startResponse.Content.ReadAsStringAsync(cancellationToken));
        Guid runId = startDoc.RootElement.GetProperty("runId").GetGuid();

        KernQueueWorker worker = factory.Services.GetRequiredService<KernQueueWorker>();
        Assert.True(await worker.ProcessOnceAsync(cancellationToken: cancellationToken) >= 1);

        using HttpResponseMessage waitingResponse = await client.GetAsync(
            new Uri($"/api/workflows/{runId}", UriKind.Relative),
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, waitingResponse.StatusCode);
        string waitingJson = await waitingResponse.Content.ReadAsStringAsync(cancellationToken);
        Assert.DoesNotContain("outputJson", waitingJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payloadJson", waitingJson, StringComparison.OrdinalIgnoreCase);

        using JsonDocument waitingDoc = JsonDocument.Parse(waitingJson);
        JsonElement waitingStatus = waitingDoc.RootElement.GetProperty("run").GetProperty("status");
        Assert.Equal(JsonValueKind.String, waitingStatus.ValueKind);
        Assert.Equal("Waiting", waitingStatus.GetString());

        Assert.Contains(
            waitingDoc.RootElement.GetProperty("steps").EnumerateArray(),
            static step => string.Equals(step.GetProperty("stepKey").GetString(), "record.submission", StringComparison.Ordinal));

        string tokenId = waitingDoc.RootElement
            .GetProperty("tokens")
            .EnumerateArray()
            .Single()
            .GetProperty("tokenId")
            .GetString()!;

        using HttpResponseMessage resolveResponse = await client.PostAsJsonAsync(
            new Uri($"/api/workflows/tokens/{tokenId}", UriKind.Relative),
            new { approved = true, note = "Looks great" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, resolveResponse.StatusCode);

        using HttpResponseMessage duplicateResponse = await client.PostAsJsonAsync(
            new Uri($"/api/workflows/tokens/{tokenId}", UriKind.Relative),
            new { approved = true, note = "Duplicate" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, duplicateResponse.StatusCode);

        using HttpResponseMessage unknownTokenResponse = await client.PostAsJsonAsync(
            new Uri("/api/workflows/tokens/00000000000000000000000000000000", UriKind.Relative),
            new { approved = true, note = "Missing" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownTokenResponse.StatusCode);

        Assert.True(await worker.ProcessOnceAsync(cancellationToken: cancellationToken) >= 1);

        using HttpResponseMessage completedResponse = await client.GetAsync(
            new Uri($"/api/workflows/{runId}", UriKind.Relative),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, completedResponse.StatusCode);

        using JsonDocument completedDoc = JsonDocument.Parse(await completedResponse.Content.ReadAsStringAsync(cancellationToken));
        JsonElement completedStatus = completedDoc.RootElement.GetProperty("run").GetProperty("status");
        Assert.Equal(JsonValueKind.String, completedStatus.ValueKind);
        Assert.Equal("Completed", completedStatus.GetString());

        List<TaskItem>? tasks = await client.GetFromJsonAsync<List<TaskItem>>(
            new Uri("/api/tasks", UriKind.Relative),
            cancellationToken);
        Assert.NotNull(tasks);
        TaskItem updatedTask = Assert.Single(tasks, t => t.Id == createdTask.Id);
        Assert.True(updatedTask.Done);
    }

    private static KernOptions CreateCommandOptions(
        IQueueDriver driver,
        IWorkflowStore store,
        TimeProvider timeProvider,
        TestConsole console)
    {
        KernOptions options = new()
        {
            AppName = "Kern Workflow Validation Tests",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddSingleton(timeProvider);
                services.AddKernJobs(static jobs =>
                {
                    jobs.RegisterWorkflow<SampleWorkflow, SampleWorkflowHandler>(name: "sample.workflow");
                });
                services.AddSingleton(driver);
                services.AddSingleton(store);
            },
        };

        options.AddKernWorkflowCommands();
        return options;
    }

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(200);
        return console;
    }

    private sealed record ReservedJob : IKernJob;
    private sealed class ReservedJobHandler : IKernJobHandler<ReservedJob>
    {
        public Task HandleAsync(ReservedJob job, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record SampleWorkflow(string Input) : IKernWorkflow;
    private sealed record SecondWorkflow(string Input) : IKernWorkflow;
    private sealed record UnregisteredWorkflow(string Input) : IKernWorkflow;
    private sealed record TokenPayload(string Secret);

    private sealed class SampleWorkflowHandler : IKernWorkflowHandler<SampleWorkflow>
    {
        public async Task ExecuteAsync(WorkflowRun run, SampleWorkflow workflow, CancellationToken cancellationToken)
        {
            _ = await run.StepAsync("capture.secret", static _ => Task.FromResult(_stepSecretSentinel), cancellationToken);
            _ = await run.WaitForAsync<TokenPayload>("await.secret", cancellationToken: cancellationToken);
        }
    }

    private sealed class SecondWorkflowHandler : IKernWorkflowHandler<SecondWorkflow>
    {
        public Task ExecuteAsync(WorkflowRun run, SecondWorkflow workflow, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
