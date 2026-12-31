using Kern.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kern.Verify.Browser;

/// <summary>
/// Starts an ephemeral loopback Kestrel instance on <c>http://127.0.0.1:0</c> on demand for headless
/// browser verification when no live <c>--url</c> is provided. Zero port conflicts and parallel-safe.
/// </summary>
public sealed class EphemeralLoopbackHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private EphemeralLoopbackHost(WebApplication app, Uri baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public Uri BaseUrl { get; }

    public IServiceProvider Services => _app.Services;

    public static async Task<EphemeralLoopbackHost> StartAsync(
        KernOptions sourceOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceOptions);

        KernOptions clone = new()
        {
            AppName = sourceOptions.AppName,
            HealthPath = sourceOptions.HealthPath,
            ReadinessPath = sourceOptions.ReadinessPath,
            EnableRazorComponents = sourceOptions.EnableRazorComponents,
            EnableStaticAssets = sourceOptions.EnableStaticAssets,
            Role = sourceOptions.Role,
            ShutdownTimeout = sourceOptions.ShutdownTimeout,
            Configuration = sourceOptions.Configuration,
            ConfigureBuilder = builder =>
            {
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                sourceOptions.ConfigureBuilder?.Invoke(builder);
            },
            ConfigureServices = sourceOptions.ConfigureServices,
            ConfigureMiddleware = sourceOptions.ConfigureMiddleware,
            Register = sourceOptions.Register,
            TimeProvider = sourceOptions.TimeProvider,
            Console = sourceOptions.Console,
        };

        clone.Routes.Web = sourceOptions.Routes.Web;
        clone.Routes.Api = sourceOptions.Routes.Api;
        clone.Routes.Bare = sourceOptions.Routes.Bare;
        clone.Routes.ApiPrefix = sourceOptions.Routes.ApiPrefix;

        foreach (IKernPackage package in sourceOptions.Packages)
        {
            clone.Packages.Add(package);
        }

        foreach (IKernCommand command in sourceOptions.Commands)
        {
            clone.Commands.Add(command);
        }

        WebApplication app = KernApp.Build([], clone);
        try
        {
            await app.StartAsync(cancellationToken);
            IServer server = app.Services.GetRequiredService<IServer>();
            IServerAddressesFeature? addressesFeature = server.Features.Get<IServerAddressesFeature>();
            string? address = addressesFeature?.Addresses.FirstOrDefault();

            if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address, UriKind.Absolute, out Uri? baseUrl))
            {
                throw new InvalidOperationException("Failed to determine ephemeral loopback Kestrel address.");
            }

            return new EphemeralLoopbackHost(app, baseUrl);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
