using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Kern.Core;
using Kern.Playground.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class RoutingTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly string[] _listArgs = ["list"];
    private static readonly string[] _routeListArgs = ["route:list"];
    private static readonly string[] _unknownArgs = ["does:not:exist"];
    private static readonly string[] _echoArgs = ["custom:echo", "alpha", "beta"];
    private static readonly string[] _expectedEchoArgs = ["alpha", "beta"];

    private readonly WebApplicationFactory<Program> _factory;

    public RoutingTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task HealthEndpoint_ReturnsHealthy()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/up", UriKind.Relative), cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", body);
    }

    [Fact]
    public async Task ApiPing_ReturnsPong()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/ping", UriKind.Relative), cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("pong", body);
    }

    [Fact]
    public async Task ApiTasks_ReturnsSeededTaskList()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/tasks", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        List<TaskItem>? tasks = await response.Content.ReadFromJsonAsync<List<TaskItem>>(cancellationToken);
        Assert.NotNull(tasks);
        Assert.True(tasks.Count >= 3);
        Assert.Contains(tasks, static task => task.Title.Contains("Bootstrap/AppOptions.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void RouteInspector_DiscoversPlaygroundRoutesWithMethodsAndNames()
    {
        IReadOnlyList<KernRouteDescriptor> routes = KernRouteInspector.GetRoutes(
            _factory.Services.GetServices<EndpointDataSource>());

        Assert.Contains(routes, static route =>
            string.Equals(route.Pattern, "/up", StringComparison.Ordinal)
            && route.Methods.Count > 0);

        KernRouteDescriptor home = Assert.Single(routes, static route =>
            string.Equals(route.Pattern, "/", StringComparison.Ordinal)
            && route.Methods.Contains("GET", StringComparer.Ordinal));
        Assert.Equal("home", home.Name);

        KernRouteDescriptor tasksGet = Assert.Single(routes, static route =>
            string.Equals(route.Pattern, "/tasks", StringComparison.Ordinal)
            && route.Methods.Contains("GET", StringComparer.Ordinal));
        Assert.Equal("tasks.index", tasksGet.Name);

        KernRouteDescriptor tasksPost = Assert.Single(routes, static route =>
            string.Equals(route.Pattern, "/tasks", StringComparison.Ordinal)
            && route.Methods.Contains("POST", StringComparer.Ordinal));
        Assert.Equal("tasks.store", tasksPost.Name);

        KernRouteDescriptor ssr = Assert.Single(routes, static route =>
            string.Equals(route.Pattern, "/ssr", StringComparison.Ordinal)
            && route.Methods.Contains("GET", StringComparer.Ordinal));
        Assert.Equal("ssr.home", ssr.Name);

        KernRouteDescriptor apiPing = Assert.Single(routes, static route =>
            string.Equals(route.Pattern, "/api/ping", StringComparison.Ordinal)
            && route.Methods.Contains("GET", StringComparer.Ordinal));
        Assert.Equal("api.ping", apiPing.Name);

        KernRouteDescriptor apiTasksGet = Assert.Single(routes, static route =>
            string.Equals(route.Pattern, "/api/tasks", StringComparison.Ordinal)
            && route.Methods.Contains("GET", StringComparer.Ordinal));
        Assert.Equal("api.tasks.index", apiTasksGet.Name);

        KernRouteDescriptor apiTasksPost = Assert.Single(routes, static route =>
            string.Equals(route.Pattern, "/api/tasks", StringComparison.Ordinal)
            && route.Methods.Contains("POST", StringComparer.Ordinal));
        Assert.Equal("api.tasks.store", apiTasksPost.Name);
    }

    [Fact]
    public async Task RunAsync_ListCommand_OutputsBuiltInAndCustomCommands()
    {
        using TestConsole console = new();
        console.Profile.Width = 120;

        KernOptions options = CreateCommandOptions(console);
        options.Commands.Add(new RecordingEchoCommand());

        int exitCode = await KernApp.RunAsync(_listArgs, options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Contains("serve", console.Output, StringComparison.Ordinal);
        Assert.Contains("list", console.Output, StringComparison.Ordinal);
        Assert.Contains("route:list", console.Output, StringComparison.Ordinal);
        Assert.Contains("custom:echo", console.Output, StringComparison.Ordinal);
        Assert.Contains("Echo arguments with current timestamp", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_RouteListCommand_OutputsRegisteredRoutes()
    {
        using TestConsole console = new();
        console.Profile.Width = 120;

        KernOptions options = CreateCommandOptions(console);
        options.Routes.Api = static api =>
        {
            api.MapGet("/ping", static () => "pong").WithName("api.ping");
            api.MapPost("/tasks", static () => "created").WithName("api.tasks.store");
        };

        int exitCode = await KernApp.RunAsync(_routeListArgs, options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Contains("GET", console.Output, StringComparison.Ordinal);
        Assert.Contains("POST", console.Output, StringComparison.Ordinal);
        Assert.Contains("/api/ping", console.Output, StringComparison.Ordinal);
        Assert.Contains("/api/tasks", console.Output, StringComparison.Ordinal);
        Assert.Contains("/up", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RouteInspector_FiltersStaticAssetsByDefaultAndDeduplicatesWhenIncluded()
    {
        IEnumerable<EndpointDataSource> dataSources = _factory.Services.GetServices<EndpointDataSource>();

        IReadOnlyList<KernRouteDescriptor> defaultRoutes = KernRouteInspector.GetRoutes(dataSources);
        Assert.DoesNotContain(defaultRoutes, static route =>
            route.Pattern.StartsWith("_framework/", StringComparison.Ordinal)
            || route.Pattern.StartsWith("/_framework/", StringComparison.Ordinal)
            || string.Equals(route.Pattern, "{**path:file}", StringComparison.Ordinal));
        AssertNoDuplicateRoutes(defaultRoutes);

        IReadOnlyList<KernRouteDescriptor> allRoutes = KernRouteInspector.GetRoutes(
            dataSources,
            includeStaticAssets: true);
        Assert.Contains(allRoutes, static route =>
            route.Pattern.Contains("css/kern.css", StringComparison.Ordinal));
        AssertNoDuplicateRoutes(allRoutes);
    }

    [Fact]
    public async Task RunAsync_RouteListCommand_HandlesAllAndRejectsUnknownArguments()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        using (TestConsole defaultConsole = new())
        {
            defaultConsole.Profile.Width = 120;
            KernOptions options = CreateStaticAssetCommandOptions(defaultConsole);

            int exitCode = await KernApp.RunAsync(_routeListArgs, options, cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("/api/ping", defaultConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("{**path:file}", defaultConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole allConsole = new())
        {
            allConsole.Profile.Width = 120;
            KernOptions options = CreateStaticAssetCommandOptions(allConsole);

            int exitCode = await KernApp.RunAsync(["route:list", "--all"], options, cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("/api/ping", allConsole.Output, StringComparison.Ordinal);
            Assert.Contains("{**path:file}", allConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole bogusConsole = new())
        {
            bogusConsole.Profile.Width = 120;
            KernOptions options = CreateStaticAssetCommandOptions(bogusConsole);

            int exitCode = await KernApp.RunAsync(["route:list", "--bogus"], options, cancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Contains("--bogus", bogusConsole.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RunAsync_UnknownCommand_ReportsErrorAndReturnsOne()
    {
        using TestConsole console = new();
        console.Profile.Width = 120;

        KernOptions options = CreateCommandOptions(console);

        int exitCode = await KernApp.RunAsync(_unknownArgs, options, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Contains("Unknown Command", console.Output, StringComparison.Ordinal);
        Assert.Contains("does:not:exist", console.Output, StringComparison.Ordinal);
        Assert.Contains("list", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_CustomCommand_ReceivesArgumentsAndInjectedTimeProvider()
    {
        using TestConsole console = new();
        console.Profile.Width = 120;

        DateTimeOffset fixedNow = new(2026, 6, 15, 10, 30, 0, TimeSpan.Zero);
        FakeTimeProvider timeProvider = new(fixedNow);
        RecordingEchoCommand command = new();

        KernOptions options = CreateCommandOptions(console);
        options.TimeProvider = timeProvider;
        options.Commands.Add(command);

        int exitCode = await KernApp.RunAsync(_echoArgs, options, TestContext.Current.CancellationToken);

        Assert.Equal(42, exitCode);
        Assert.Equal<string>(_expectedEchoArgs, command.ReceivedArguments);
        Assert.Equal(fixedNow, command.ObservedTimestamp);
        Assert.Contains("alpha beta", console.Output, StringComparison.Ordinal);
        Assert.Contains("2026-06-15T10:30:00", console.Output, StringComparison.Ordinal);
    }

    private static KernOptions CreateCommandOptions(TestConsole console) =>
        new()
        {
            Console = console,
            EnableStaticAssets = false,
            EnableRazorComponents = false,
        };

    private static KernOptions CreateStaticAssetCommandOptions(TestConsole console) =>
        new()
        {
            Console = console,
            EnableStaticAssets = false,
            EnableRazorComponents = false,
            Routes =
            {
                Bare = static bare => bare.MapGet("{**path:file}", static () => "asset"),
                Api = static api => api.MapGet("/ping", static () => "pong").WithName("api.ping"),
            },
        };

    private static void AssertNoDuplicateRoutes(IReadOnlyList<KernRouteDescriptor> routes)
    {
        HashSet<(string Pattern, string Methods, string? Name)> seen = [];
        foreach (KernRouteDescriptor route in routes)
        {
            string methodsKey = string.Join(",", route.Methods);
            Assert.True(
                seen.Add((route.Pattern, methodsKey, route.Name)),
                $"Duplicate route entry found: {methodsKey} {route.Pattern} ({route.Name}).");
        }
    }

    private sealed class RecordingEchoCommand : IKernCommand
    {
        public string Name => "custom:echo";

        public string Description => "Echo arguments with current timestamp";

        public IReadOnlyList<string> ReceivedArguments { get; private set; } = [];

        public DateTimeOffset ObservedTimestamp { get; private set; }

        public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
        {
            ReceivedArguments = [.. context.Arguments];
            ObservedTimestamp = context.TimeProvider.GetUtcNow();

            string argsText = string.Join(' ', context.Arguments);
            string timestamp = ObservedTimestamp.ToString("O", CultureInfo.InvariantCulture);
            context.Console.MarkupLine($"{Markup.Escape(timestamp)} {Markup.Escape(argsText)}");

            return Task.FromResult(42);
        }
    }
}
