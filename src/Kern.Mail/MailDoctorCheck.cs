using Kern.Core.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Kern.Mail;

/// <summary>
/// Configuration sanity check warning when in-memory mail transport is active in Production.
/// </summary>
internal sealed class MailDoctorCheck : IKernDoctorCheck
{
    private readonly IMailTransport _transport;

    public MailDoctorCheck(IMailTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    public string Name => "config:mail_transport";

    public Task<HealthCheckResult> CheckAsync(KernDoctorContext context, CancellationToken cancellationToken = default)
    {
        string transport = _transport.TransportName;
        if (string.Equals(transport, "in-memory", StringComparison.OrdinalIgnoreCase) && context.Environment.IsProduction())
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "Mail transport 'in-memory' is active in Production; emails will not be delivered."));
        }

        return Task.FromResult(HealthCheckResult.Healthy($"Mail transport '{transport}' configured."));
    }
}
