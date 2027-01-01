using Kern.Core.Http;
using Kern.Mail.Rendering;
using Kern.Mail.Transports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Mail;

public static class KernMailExtensions
{
    public static IServiceCollection AddKernMail(
        this IServiceCollection services,
        Action<KernMailOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernMailOptions options = new();
        configure?.Invoke(options);
        KernMailValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<IKernMailTemplateRenderer, RazorMailTemplateRenderer>();
        services.AddScoped<IKernMailer, KernMailer>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Kern.Core.Notifications.INotificationChannel, Notifications.MailNotificationChannel>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Kern.Data.Outbox.IOutboxHandler, Outbox.MailOutboxHandler>());

        if (options.TransportFactory is not null)
        {
            services.AddSingleton(options.TransportFactory);
        }
        else if (options.Smtp is not null)
        {
            services.AddSingleton<IMailTransport>(sp => new SmtpMailTransport(
                options,
                sp.GetService<TimeProvider>()));
        }
        else if (options.HttpApi is not null)
        {
            TimeSpan mailTimeout = options.HttpApi.Timeout;
            services.AddHttpClient(options.HttpApi.HttpClientName)
                .AddKernStandardResilience(resilience =>
                    KernHttpResilienceExtensions.ApplyBoundedTimeouts(
                        resilience,
                        mailTimeout,
                        disableRetriesForUnsafeMethods: true));
            services.AddSingleton<IMailTransport>(sp => new HttpApiMailTransport(
                options,
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton(sp => new InMemoryMailTransport(
                options,
                sp.GetService<TimeProvider>()));
            services.AddSingleton<IMailTransport>(static sp => sp.GetRequiredService<InMemoryMailTransport>());
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<Kern.Core.Health.IKernDoctorCheck, MailDoctorCheck>());

        if (options.RegisterHealthCheck)
        {
            services.AddHealthChecks()
                .AddCheck<KernMailHealthCheck>("kern_mail", tags: [Kern.Core.Health.KernHealthTags.Ready]);
        }

        return services;
    }
}
