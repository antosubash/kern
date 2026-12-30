using Kern.Core;
using Kern.Verify.Commands;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Kern.Verify;

public static class KernVerifyExtensions
{
    public static IServiceCollection AddKernVerify(
        this IServiceCollection services,
        Action<KernVerifyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernVerifyOptions options = new();
        configure?.Invoke(options);
        KernVerifyValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.TryAddSingleton<IKernVerifyReportStore, InMemoryVerifyReportStore>();
        services.AddSingleton<KernVerifyRunner>();

        services.AddLogging(static logging =>
        {
            logging.AddFilter("System.Net.Http.HttpClient.Kern.Verify.Live", Microsoft.Extensions.Logging.LogLevel.Warning);
            logging.AddFilter("Microsoft.AspNetCore.StaticFiles.StaticFileMiddleware", Microsoft.Extensions.Logging.LogLevel.Error);
        });

        services.AddHttpClient(LiveVerifyTransport.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler
            {
                AllowAutoRedirect = false,
            });

        return services;
    }

    public static KernOptions AddKernVerifyCommands(this KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Commands.Add(new VerifyCommand());
        return options;
    }
}
