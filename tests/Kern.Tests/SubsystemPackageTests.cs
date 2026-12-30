using System.Net;
using System.Text.Json;
using Kern.AI;
using Kern.AI.Stores;
using Kern.AI.Testing;
using Kern.Core;
using Kern.Data;
using Kern.Inertia;
using Kern.Jobs;
using Kern.Playground.Bootstrap;
using Kern.Playground.Data;
using Kern.Playground.Packages;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class SubsystemPackageTests
{
    [Fact]
    public async Task Packages_CanContributeJobsRealtimeChannelsAndInertiaPropsRegardlessOfOrder()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };

        // Intentionally register the third-party package BEFORE the subsystem packages to verify order-independence.
        options.Packages.Add(new InspirePackage());
        options.Packages.Add(new KernJobsPackage());
        options.Packages.Add(new KernRealtimePackage());
        options.Packages.Add(new KernInertiaPackage(static inertia =>
        {
            inertia.UseVite = false;
            inertia.Share = static (_, _) => Task.FromResult(new InertiaProps
            {
                ["appOnly"] = true,
            });
        }));

        options.Routes.Web = static routes =>
        {
            routes.MapGet("/inertia-demo", static () => Inertia.Inertia.Render("Demo/Index", new { ok = true }));
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        KernJobRegistry jobRegistry = app.Services.GetRequiredService<KernJobRegistry>();
        KernJobRegistration jobRegistration = jobRegistry.GetRequired(typeof(LogQuoteJob));
        Assert.Equal("inspire.log-quote", jobRegistration.Name);

        KernChannelRegistry channelRegistry = app.Services.GetRequiredService<KernChannelRegistry>();
        Assert.True(channelRegistry.TryMatch("inspire", out _, out _));

        IReadOnlyList<IKernCommand> commands = KernApp.GetAllCommands(options);
        Assert.Contains(commands, static c => c.Name == "inspire:quote");
        Assert.Contains(commands, static c => c.Name == "queue:work");
        Assert.Contains(commands, static c => c.Name == "workflow:list");

        using HttpClient client = app.GetTestClient();
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri("/inertia-demo", UriKind.Relative));
        request.Headers.Add("X-Inertia", "true");

        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement props = doc.RootElement.GetProperty("props");
        Assert.True(props.GetProperty("appOnly").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(props.GetProperty("inspireQuote").GetString()));

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Playground_WiresPackagesAndServesInspireRoutes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create();
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static builder => builder.WebHost.UseTestServer();

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage response = await client.GetAsync(
            new Uri("/api/inspire", UriKind.Relative),
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.Contains("quote", body, StringComparison.Ordinal);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public void Validate_RefusesUnconsumedSubsystemBuilders()
    {
        KernOptions options = new()
        {
            Register = static app =>
            {
                app.Jobs(static jobs => jobs.RegisterJob<LogQuoteJob, LogQuoteJobHandler>(name: "orphan.job"));
                app.Realtime(static rt => rt.AddPublicChannel("orphan"));
                app.ShareInertiaProps(static (_, _) => Task.FromResult(new InertiaProps { ["k"] = 1 }));
            },
        };

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernStartupValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("KernJobsPackage is not installed", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("KernRealtimePackage is not installed", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("KernInertiaPackage is not installed", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_AggregatesAllSubsystemValidationErrorsAndRejectsDuplicates()
    {
        Assert.Throws<ArgumentNullException>(() => new KernPostgresPackage<PlaygroundDbContext>(null!));

        KernOptions options = new()
        {
            Register = static app =>
            {
                app.Jobs(null!);
                app.Realtime(null!);
                app.ShareInertiaProps(null!);
            },
        };
        options.Packages.Add(new KernPostgresPackage<PlaygroundDbContext>(static pg => pg.ConnectionString = " "));
        options.Packages.Add(new KernJobsPackage(static jobs => jobs.DefaultQueue = "BAD QUEUE"));
        options.Packages.Add(new KernRealtimePackage(static rt => rt.HubPath = "no-slash"));
        options.Packages.Add(new KernRealtimePackage());
        options.Packages.Add(new KernInertiaPackage(static inertia => inertia.RealtimeHubPath = "bad"));
        options.Packages.Add(new KernInertiaPackage());

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernStartupValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("ConnectionString", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("DefaultQueue", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("HubPath", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("RealtimeHubPath", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("duplicates package", StringComparison.Ordinal) && e.Contains("KernRealtimePackage", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("duplicates package", StringComparison.Ordinal) && e.Contains("KernInertiaPackage", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Jobs configuration callback must not be null", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Realtime configuration callback must not be null", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ShareInertiaProps callback must not be null", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KernAIPackage_ValidatesOptionsWiresServicesAndRegistersCommands()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        Assert.Throws<ArgumentNullException>(() => new KernAIPackage(null!));

        KernOptions invalidOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        invalidOptions.Packages.Add(new KernAIPackage(static ai =>
        {
            ai.DefaultApprovalTimeout = TimeSpan.Zero;
            ai.RegisterAgent(
                string.Empty,
                static sp => sp.GetRequiredService<IChatClient>().AsAIAgent(
                    instructions: "Invalid agent.",
                    name: "invalid",
                    services: sp));
        }));

        KernStartupException startupException = Assert.Throws<KernStartupException>(
            () => KernApp.Build([], invalidOptions));

        Assert.Contains(startupException.Errors, static e => e.Contains("DefaultApprovalTimeout", StringComparison.Ordinal));
        Assert.Contains(startupException.Errors, static e => e.Contains("Agents[0].Name", StringComparison.Ordinal));

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernAIPackage(static ai =>
        {
            ai.ChatClientFactory = static _ => new ScriptedChatClient();
            ai.RegisterAgent(
                "assistant",
                static sp => sp.GetRequiredService<IChatClient>().AsAIAgent(
                    instructions: "Test assistant.",
                    name: "assistant",
                    services: sp));
        }));

        IReadOnlyList<IKernCommand> commands = KernApp.GetAllCommands(options);
        Assert.Contains(commands, static c => c.Name == "ai:agents");
        Assert.Contains(commands, static c => c.Name == "ai:tools");
        Assert.Contains(commands, static c => c.Name == "ai:sessions");

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        IKernAgentRegistry agentRegistry = app.Services.GetRequiredService<IKernAgentRegistry>();
        Assert.Contains("assistant", agentRegistry.RegisteredAgents);

        IAgentSessionStore sessionStore = app.Services.GetRequiredService<IAgentSessionStore>();
        Assert.IsType<InMemoryAgentSessionStore>(sessionStore);

        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        IChatClient chatClient = scope.ServiceProvider.GetRequiredService<IChatClient>();
        Assert.IsType<ScriptedChatClient>(chatClient);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task KernAIPackage_ParameterlessConstructorUsesDefaults()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernAIPackage());

        IReadOnlyList<IKernCommand> commands = KernApp.GetAllCommands(options);
        Assert.Contains(commands, static c => c.Name == "ai:agents");
        Assert.Contains(commands, static c => c.Name == "ai:tools");
        Assert.Contains(commands, static c => c.Name == "ai:sessions");

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        Assert.IsType<InMemoryAgentSessionStore>(app.Services.GetRequiredService<IAgentSessionStore>());
        Assert.Empty(app.Services.GetRequiredService<IKernAgentRegistry>().RegisteredAgents);

        await app.StopAsync(cancellationToken);
    }
}
