using System.Net;
using Kern.Core;
using Kern.Data.Outbox;
using Kern.Jobs;
using Kern.Jobs.Scheduling;
using Kern.Jobs.Ticks;
using Kern.Jobs.Worker;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kern.Tests;

public sealed class AppRoleTests
{
    private static readonly Uri _upUri = new("/up", UriKind.Relative);
    private static readonly Uri _rootUri = new("/", UriKind.Relative);
    private static readonly Uri _pingUri = new("/api/ping", UriKind.Relative);

    [Fact]
    public async Task DefaultAllRole_ServesWebRoutesAndRegistersWorkerHostedServices()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = CreateOptions();

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        Assert.Equal(KernAppRole.All, app.Services.GetRequiredService<KernRuntimeRole>().Role);

        IHostedService[] hostedServices = [.. app.Services.GetServices<IHostedService>()];
        Assert.Contains(hostedServices, static s => s is KernSchedulerHostedService);
        Assert.Contains(hostedServices, static s => s is KernTickHostedService);
        Assert.Contains(hostedServices, static s => s is KernOutboxRelayService);
        Assert.DoesNotContain(hostedServices, static s => s is KernQueueWorkerHostedService);

        using HttpClient client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_upUri, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_rootUri, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_pingUri, ct)).StatusCode);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task WebRole_ServesHttpEndpointsAndSkipsBackgroundWorkers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = CreateOptions();

        await using WebApplication app = KernApp.Build(["--role", "web"], options);
        await app.StartAsync(ct);

        Assert.Equal(KernAppRole.Web, app.Services.GetRequiredService<KernRuntimeRole>().Role);

        IHostedService[] hostedServices = [.. app.Services.GetServices<IHostedService>()];
        Assert.DoesNotContain(hostedServices, static s => s is KernQueueWorkerHostedService);
        Assert.DoesNotContain(hostedServices, static s => s is KernSchedulerHostedService);
        Assert.DoesNotContain(hostedServices, static s => s is KernTickHostedService);
        Assert.DoesNotContain(hostedServices, static s => s is KernOutboxRelayService);

        // Producer APIs remain available so web requests can enqueue jobs and outbox records.
        Assert.NotNull(app.Services.GetRequiredService<IKernQueue>());
        Assert.NotNull(app.Services.GetRequiredService<IKernOutbox>());
        Assert.NotNull(app.Services.GetRequiredService<IKernBroadcaster>());

        using HttpClient client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_upUri, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_rootUri, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_pingUri, ct)).StatusCode);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task WorkerRole_ExposesHealthSkipsWebRoutesAndProcessesQueuedJobs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TaskCompletionSource<string> jobProcessed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        KernOptions options = CreateOptions(jobProcessed);

        await using WebApplication app = KernApp.Build(["--role=worker"], options);
        await app.StartAsync(ct);

        Assert.Equal(KernAppRole.Worker, app.Services.GetRequiredService<KernRuntimeRole>().Role);

        IHostedService[] hostedServices = [.. app.Services.GetServices<IHostedService>()];
        Assert.Contains(hostedServices, static s => s is KernQueueWorkerHostedService);
        Assert.Contains(hostedServices, static s => s is KernSchedulerHostedService);
        Assert.Contains(hostedServices, static s => s is KernTickHostedService);
        Assert.Contains(hostedServices, static s => s is KernOutboxRelayService);
        Assert.DoesNotContain(hostedServices, static s => string.Equals(s.GetType().Name, "KernRealtimeBridgeService", StringComparison.Ordinal));

        using HttpClient client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_upUri, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(_rootUri, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(_pingUri, ct)).StatusCode);

        IKernQueue queue = app.Services.GetRequiredService<IKernQueue>();
        _ = await queue.DispatchAsync(new SignalJob("from-worker-role"), cancellationToken: ct);

        string value = await jobProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("from-worker-role", value);

        await app.StopAsync(ct);
    }

    [Fact]
    public void KernRoleConfiguration_ResolvesAndCliTakesPrecedence()
    {
        IConfiguration envWorker = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["KERN_ROLE"] = "WORKER" })
            .Build();

        KernOptions envOptions = CreateOptions();
        envOptions.Configuration = envWorker;
        using (WebApplication workerApp = KernApp.Build([], envOptions))
        {
            Assert.Equal(KernAppRole.Worker, workerApp.Services.GetRequiredService<KernRuntimeRole>().Role);
        }

        // CLI flag overrides KERN_ROLE environment/config value.
        KernOptions overrideOptions = CreateOptions();
        overrideOptions.Configuration = envWorker;
        using (WebApplication webApp = KernApp.Build(["--role", "web"], overrideOptions))
        {
            Assert.Equal(KernAppRole.Web, webApp.Services.GetRequiredService<KernRuntimeRole>().Role);
        }

        // CLI flag also overrides an invalid KERN_ROLE value because precedence selects CLI first.
        IConfiguration invalidEnv = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["KERN_ROLE"] = "invalid" })
            .Build();
        KernOptions invalidEnvOverridden = CreateOptions();
        invalidEnvOverridden.Configuration = invalidEnv;
        using (WebApplication app = KernApp.Build(["--role", "web"], invalidEnvOverridden))
        {
            Assert.Equal(KernAppRole.Web, app.Services.GetRequiredService<KernRuntimeRole>().Role);
        }
    }

    [Theory]
    [InlineData("--role", "scheduler")]
    [InlineData("--role", "")]
    [InlineData("--role", "   ")]
    [InlineData("--role", " web ")]
    [InlineData("--role=")]
    [InlineData("--role=bogus")]
    public void InvalidOrBlankCliRole_ThrowsStartupException(params string[] args)
    {
        KernOptions options = CreateOptions();
        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build(args, options));
        Assert.NotEmpty(ex.Errors);
    }

    [Fact]
    public void MissingOrDuplicateCliRole_ThrowsStartupException()
    {
        Assert.Throws<KernStartupException>(() => KernApp.Build(["--role"], CreateOptions()));
        Assert.Throws<KernStartupException>(() => KernApp.Build(["--role", "--other"], CreateOptions()));

        KernStartupException duplicate = Assert.Throws<KernStartupException>(
            () => KernApp.Build(["--role", "web", "--role", "worker"], CreateOptions()));
        Assert.Contains(duplicate.Errors, static e => e.Contains("Duplicate '--role'", StringComparison.Ordinal));

        KernStartupException duplicateSame = Assert.Throws<KernStartupException>(
            () => KernApp.Build(["--role=web", "--role", "web"], CreateOptions()));
        Assert.Contains(duplicateSame.Errors, static e => e.Contains("Duplicate '--role'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("api")]
    [InlineData("web ")]
    public void InvalidOrBlankConfigRole_ThrowsStartupException(string rawRole)
    {
        KernOptions options = CreateOptions();
        options.Configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["KERN_ROLE"] = rawRole })
            .Build();

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build([], options));
        Assert.Contains(ex.Errors, static e => e.Contains("KERN_ROLE", StringComparison.Ordinal));
    }

    [Fact]
    public void InvalidOptionsAndNegativeTimeouts_AreAggregatedTogether()
    {
        KernOptions options = new()
        {
            AppName = "   ",
            Role = (KernAppRole)99,
            ShutdownTimeout = TimeSpan.FromSeconds(-2),
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernJobsPackage(static jobs =>
        {
            jobs.ShutdownDrainTimeout = TimeSpan.FromSeconds(-1);
        }));

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernApp.Build(["--role", "nope"], options));
        Assert.Contains(ex.Errors, static e => e.Contains("Invalid role 'nope'", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Role value '99'", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("ShutdownTimeout", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("AppName", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("ShutdownDrainTimeout", StringComparison.Ordinal));
    }

    [Fact]
    public void ExtractCliRole_StopsAtTerminatorAndPreservesUnrelatedArgs()
    {
        KernAppRoleResolver.ExtractCliRole(
            ["--urls", "http://0.0.0.0:8080", "--role", "worker", "--", "--role", "ignored"],
            out KernAppRole? cliRole,
            out string[] remaining,
            out IReadOnlyList<string> errors);

        Assert.Empty(errors);
        Assert.Equal(KernAppRole.Worker, cliRole);
        Assert.Equal(["--urls", "http://0.0.0.0:8080", "--", "--role", "ignored"], remaining);
    }

    [Fact]
    public async Task ConsoleCommandWithOwnRoleOption_DoesNotCollideWithHostRoleFlag()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string> capturedArgs = [];
        KernOptions options = CreateOptions();
        options.Commands.Add(new EchoArgsCommand(capturedArgs));

        int exitCode = await KernApp.RunAsync(["test:echo", "--role", "Beta"], options, ct);

        Assert.Equal(0, exitCode);
        Assert.Equal(["--role", "Beta"], capturedArgs);
    }

    private sealed class EchoArgsCommand(List<string> capturedArgs) : IKernCommand
    {
        public string Name => "test:echo";

        public string Description => "Captures raw command arguments for tests.";

        public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
        {
            capturedArgs.AddRange(context.Arguments);
            return Task.FromResult(0);
        }
    }

    private static KernOptions CreateOptions(TaskCompletionSource<string>? jobProcessed = null)
    {
        KernOptions options = new()
        {
            AppName = "RoleTestApp",
            EnableStaticAssets = false,
            EnableRazorComponents = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services =>
            {
                if (jobProcessed is not null)
                {
                    services.AddSingleton(jobProcessed);
                }
            },
        };

        options.Packages.Add(new KernJobsPackage(jobs =>
        {
            jobs.IdlePollMin = TimeSpan.FromMilliseconds(10);
            jobs.IdlePollMax = TimeSpan.FromMilliseconds(25);
            jobs.RegisterJob<SignalJob, SignalJobHandler>(name: "test.signal");
            jobs.Schedule<SignalJob>(
                name: "test.hourly",
                cronExpression: "0 * * * *",
                factory: static _ => new SignalJob("scheduled"));
            jobs.Ticks.Add(new KernTick
            {
                Name = "test.tick",
                Every = TimeSpan.FromMinutes(10),
                ExecuteAsync = static (_, _) => Task.CompletedTask,
            });
        }));
        options.Packages.Add(new KernOutboxPackage());
        options.Packages.Add(new KernRealtimePackage(static rt => rt.AddPublicChannel("updates")));

        options.Routes.Web = static web => web.MapGet("/", static () => "home");
        options.Routes.Api = static api => api.MapGet("/ping", static () => "pong");

        return options;
    }

    private sealed record SignalJob(string Value) : IKernJob;

    private sealed class SignalJobHandler(TaskCompletionSource<string>? signal = null) : IKernJobHandler<SignalJob>
    {
        public Task HandleAsync(SignalJob job, CancellationToken cancellationToken)
        {
            signal?.TrySetResult(job.Value);
            return Task.CompletedTask;
        }
    }
}
