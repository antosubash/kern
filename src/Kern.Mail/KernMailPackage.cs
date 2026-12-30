using Kern.Core;
using Kern.Jobs;
using Kern.Mail.Commands;

namespace Kern.Mail;

/// <summary>
/// Installs transactional email (<see cref="IKernMailer"/>, <see cref="IMailTransport"/>, Razor SSR template rendering,
/// <see cref="SendMailJob"/> on <c>Kern.Jobs</c>, and <c>mail:*</c> CLI commands) as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernMailPackage : IKernPackage
{
    private readonly Action<KernMailOptions>? _configure;

    public KernMailPackage(Action<KernMailOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernMailOptions resolved = new();
        _configure?.Invoke(resolved);

        app.OnAfterRegister(_ => KernMailValidator.Validate(resolved));

        app.Jobs(jobs => jobs.RegisterJob<SendMailJob, SendMailJobHandler>(
            name: SendMailJobHandler.JobName,
            configure: job =>
            {
                job.Queue = resolved.QueueName;
                job.MaxAttempts = resolved.MaxAttempts;
                job.Backoff = resolved.Backoff;
                job.Timeout = resolved.JobTimeout;
            }));

        app.ConfigureServices(services => services.AddKernMail(_configure));

        app.Commands(
            new MailInfoCommand(),
            new MailTestCommand());
    }
}
