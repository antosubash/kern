using Kern.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Notifications.Sms;

/// <summary>
/// Installs the Kern SMS notification channel (<see cref="SmsNotificationChannel"/>, <see cref="ISmsTransport"/>,
/// and startup option validation) as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernSmsPackage : IKernPackage
{
    private readonly Action<KernSmsOptions>? _configure;

    public KernSmsPackage(Action<KernSmsOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernSmsOptions resolved = new();
        _configure?.Invoke(resolved);

        app.OnAfterRegister(_ => KernSmsValidator.Validate(resolved));
        app.ConfigureServices(services => services.AddKernSms(_configure));
    }
}

/// <summary>
/// Service registration extensions for the Kern SMS notification channel.
/// </summary>
public static class KernSmsServiceCollectionExtensions
{
    public static IServiceCollection AddKernSms(
        this IServiceCollection services,
        Action<KernSmsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernSmsOptions options = new();
        configure?.Invoke(options);
        KernSmsValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);

        if (string.Equals(options.Driver, KernSmsOptions.HttpApiDriver, StringComparison.OrdinalIgnoreCase))
        {
            _ = services.AddHttpClient(HttpApiSmsTransport.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler { AllowAutoRedirect = false })
                .AddKernStandardResilience(resilience =>
                    KernHttpResilienceExtensions.ApplyBoundedTimeouts(
                        resilience,
                        options.Timeout,
                        disableRetriesForUnsafeMethods: true));
            services.AddSingleton<ISmsTransport>(sp => new HttpApiSmsTransport(
                options,
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton(sp => new InMemorySmsTransport(
                options,
                sp.GetService<TimeProvider>()));
            services.AddSingleton<ISmsTransport>(static sp => sp.GetRequiredService<InMemorySmsTransport>());
        }

        services.TryAddEnumerable(ServiceDescriptor.Scoped<INotificationChannel, SmsNotificationChannel>());
        return services;
    }
}
