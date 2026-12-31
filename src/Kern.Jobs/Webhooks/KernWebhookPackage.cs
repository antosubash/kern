using Kern.Core;
using Kern.Core.Webhooks;
using Kern.Jobs.Webhooks.Commands;
using Microsoft.AspNetCore.Builder;

namespace Kern.Jobs.Webhooks;

/// <summary>
/// Installs incoming webhook signature verification (<see cref="KernWebhookBufferingMiddleware"/>)
/// and durable multi-node outgoing webhook delivery (<see cref="IKernWebhookDispatcher"/>,
/// <see cref="IWebhookStore"/>, SSRF-protected <see cref="IHttpClientFactory"/>,
/// <see cref="WebhookDeliveryJob"/>, <see cref="WebhookOutboxHandler"/>, and <c>webhook:*</c> CLI commands).
/// </summary>
public sealed class KernWebhookPackage : IKernPackage
{
    private readonly Action<KernWebhookOptions>? _configure;

    public KernWebhookPackage(Action<KernWebhookOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernWebhookOptions previewOptions = new();
        _configure?.Invoke(previewOptions);

        app.OnAfterRegister(registrar =>
        {
            KernWebhookOptions options = new();
            _configure?.Invoke(options);
            foreach (string error in KernWebhookValidator.CollectErrors(options))
            {
                registrar.AddProblem(error);
            }
        });

        app.ConfigureServices(services => services.AddKernWebhooks(_configure));
        app.ConfigureMiddleware(static webApp => webApp.UseMiddleware<KernWebhookBufferingMiddleware>());
        app.Jobs(jobs => jobs.RegisterJob<WebhookDeliveryJob, WebhookDeliveryJobHandler>(
            name: WebhookDeliveryJob.JobName,
            configure: job =>
            {
                // Retries and exponential backoff are managed explicitly by WebhookDeliveryJobHandler.
                job.MaxAttempts = 1;
                if (!string.IsNullOrWhiteSpace(previewOptions.Queue))
                {
                    job.Queue = previewOptions.Queue;
                }
            }));
        app.Commands(
            new WebhookEndpointsCommand(),
            new WebhookStatusCommand());
    }
}
