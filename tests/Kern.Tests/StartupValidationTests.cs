using System.Net;
using Kern.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class StartupValidationTests
{
    private static readonly string[] _listArgs = ["list"];

    [Fact]
    public void Validate_AcceptsDefaultOptions()
    {
        KernOptions options = new();

        Exception? exception = Record.Exception(() => KernStartupValidator.Validate(options));

        Assert.Null(exception);
    }

    [Fact]
    public async Task Validate_AndBuild_AcceptNullHealthPathToDisableHealthEndpoint()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            HealthPath = null,
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };

        KernStartupValidator.Validate(options);

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        IReadOnlyList<KernRouteDescriptor> routes = KernRouteInspector.GetRoutes(
            app.Services.GetServices<EndpointDataSource>());

        Assert.DoesNotContain(routes, static route => string.Equals(route.Pattern, "/up", StringComparison.Ordinal));

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage response = await client.GetAsync(new Uri("/up", UriKind.Relative), cancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await app.StopAsync(cancellationToken);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("up")]
    [InlineData("/up check")]
    public void Validate_RejectsInvalidHealthPath(string healthPath)
    {
        KernOptions options = new()
        {
            HealthPath = healthPath,
        };

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernStartupValidator.Validate(options));

        Assert.Contains(exception.Errors, static error => error.Contains("HealthPath", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("api")]
    [InlineData("/api v1")]
    public void Validate_RejectsInvalidApiPrefix(string apiPrefix)
    {
        KernOptions options = new();
        options.Routes.ApiPrefix = apiPrefix;

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernStartupValidator.Validate(options));

        Assert.Contains(exception.Errors, static error => error.Contains("Routes.ApiPrefix", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Migrate")]
    [InlineData("my command")]
    [InlineData("1task")]
    public void Validate_RejectsInvalidCommandNames(string commandName)
    {
        KernOptions options = new();
        options.Commands.Add(new StubCommand(commandName));

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernStartupValidator.Validate(options));

        Assert.NotEmpty(exception.Errors);
    }

    [Fact]
    public void Validate_CollectsAllStartupErrorsIntoSingleException()
    {
        KernOptions options = new()
        {
            AppName = "   ",
            HealthPath = "health check",
        };
        options.Routes.ApiPrefix = "api v1";
        options.Commands.Add(null!);
        options.Commands.Add(new StubCommand("Bad Name"));
        options.Commands.Add(new StubCommand("9invalid"));
        options.Commands.Add(new StubCommand("dup:cmd"));
        options.Commands.Add(new StubCommand("DUP:CMD"));
        options.Commands.Add(new StubCommand("serve"));
        options.Commands.Add(new StubCommand("list"));
        options.Commands.Add(new StubCommand("route:list"));

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernStartupValidator.Validate(options));

        Assert.Contains(exception.Errors, static error => error.Contains("AppName", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("HealthPath", StringComparison.Ordinal) && error.Contains("start with '/'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("HealthPath", StringComparison.Ordinal) && error.Contains("whitespace", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("Routes.ApiPrefix", StringComparison.Ordinal) && error.Contains("start with '/'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("Routes.ApiPrefix", StringComparison.Ordinal) && error.Contains("whitespace", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("Commands[0] must not be null", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("'Bad Name'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("'9invalid'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("Duplicate command name 'DUP:CMD'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("'serve'", StringComparison.Ordinal) && error.Contains("built-in", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("'list'", StringComparison.Ordinal) && error.Contains("built-in", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static error => error.Contains("'route:list'", StringComparison.Ordinal) && error.Contains("built-in", StringComparison.Ordinal));
        Assert.Contains($"{exception.Errors.Count} configuration errors", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ThrowsKernStartupExceptionBeforeBindingServerWhenOptionsAreInvalid()
    {
        bool configureBuilderCalled = false;
        KernOptions options = new()
        {
            AppName = string.Empty,
            HealthPath = "invalid",
            ConfigureBuilder = _ => configureBuilderCalled = true,
        };

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernApp.Build([], options));

        Assert.False(configureBuilderCalled);
        Assert.Equal(2, exception.Errors.Count);
    }

    [Fact]
    public async Task RunAsync_ThrowsKernStartupExceptionWhenOptionsAreInvalid()
    {
        KernOptions options = new()
        {
            AppName = " ",
            HealthPath = "no-slash",
        };

        KernStartupException exception = await Assert.ThrowsAsync<KernStartupException>(
            () => KernApp.RunAsync(_listArgs, options, TestContext.Current.CancellationToken));

        Assert.Equal(2, exception.Errors.Count);
    }

    private sealed class StubCommand : IKernCommand
    {
        public StubCommand(string name)
        {
            Name = name;
        }

        public string Name { get; }

        public string Description => "Stub command for validation tests";

        public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }
}
