using Kern.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kern.Verify;

/// <summary>
/// Abstraction for executing HTTP requests and resolving application services during verification.
/// Enables in-process <see cref="TestServer"/> execution, live <c>--url</c> execution, and deterministic test fakes.
/// </summary>
public interface IVerifyHttpTransport : IAsyncDisposable
{
    string TargetDescription { get; }

    IServiceProvider Services { get; }

    WebApplication? App { get; }

    HttpClient CreateClient();
}

internal sealed class InProcessVerifyTransport : IVerifyHttpTransport
{
    private readonly WebApplication _app;
    private readonly TestServer _testServer;

    private InProcessVerifyTransport(WebApplication app, TestServer testServer)
    {
        _app = app;
        _testServer = testServer;
    }

    public string TargetDescription => "in-process";

    public IServiceProvider Services => _app.Services;

    public WebApplication? App => _app;

    public static async Task<InProcessVerifyTransport> StartAsync(
        KernOptions sourceOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceOptions);

        KernOptions cloned = CloneForTestServer(sourceOptions);
        WebApplication app = KernApp.Build([], cloned);
        try
        {
            await app.StartAsync(cancellationToken);
            TestServer testServer = app.GetTestServer();
            return new InProcessVerifyTransport(app, testServer);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public HttpClient CreateClient() => _testServer.CreateClient();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static KernOptions CloneForTestServer(KernOptions source)
    {
        KernOptions clone = new()
        {
            AppName = source.AppName,
            HealthPath = source.HealthPath,
            ReadinessPath = source.ReadinessPath,
            EnableRazorComponents = source.EnableRazorComponents,
            EnableStaticAssets = source.EnableStaticAssets,
            Role = source.Role,
            ShutdownTimeout = source.ShutdownTimeout,
            Configuration = source.Configuration,
            ConfigureBuilder = builder =>
            {
                builder.Logging.ClearProviders();
                builder.WebHost.UseTestServer();
                source.ConfigureBuilder?.Invoke(builder);
            },
            ConfigureServices = source.ConfigureServices,
            ConfigureMiddleware = source.ConfigureMiddleware,
            Register = source.Register,
            TimeProvider = source.TimeProvider,
            Console = source.Console,
        };

        clone.Routes.Web = source.Routes.Web;
        clone.Routes.Api = source.Routes.Api;
        clone.Routes.Bare = source.Routes.Bare;
        clone.Routes.ApiPrefix = source.Routes.ApiPrefix;

        foreach (IKernPackage package in source.Packages)
        {
            clone.Packages.Add(package);
        }

        foreach (IKernCommand command in source.Commands)
        {
            clone.Commands.Add(command);
        }

        return clone;
    }
}

internal sealed class LiveVerifyTransport : IVerifyHttpTransport
{
    public const string HttpClientName = "Kern.Verify.Live";

    private readonly IServiceProvider _services;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Uri _baseUrl;
    private readonly WebApplication? _app;

    public LiveVerifyTransport(IServiceProvider services, Uri baseUrl, WebApplication? app = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(baseUrl);

        _services = services;
        _httpClientFactory = services.GetRequiredService<IHttpClientFactory>();
        _baseUrl = baseUrl;
        _app = app;
    }

    public string TargetDescription => _baseUrl.ToString();

    public IServiceProvider Services => _services;

    public WebApplication? App => _app;

    public HttpClient CreateClient()
    {
        HttpClient client = _httpClientFactory.CreateClient(HttpClientName);
        client.BaseAddress = _baseUrl;
        return client;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
