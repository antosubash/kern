using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Kern.Mail;

/// <summary>
/// Readiness health check verifying mail transport reachability without sending email
/// or leaking credentials, endpoints, or raw exception details (Rule 14).
/// </summary>
public sealed class KernMailHealthCheck : IHealthCheck
{
    private readonly IMailTransport _transport;

    public KernMailHealthCheck(IMailTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _transport.CheckHealthAsync(cancellationToken);
            return HealthCheckResult.Healthy($"Mail transport '{_transport.TransportName}' is reachable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Health checks must catch arbitrary transport failures and return a redacted Unhealthy status (Rule 14).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Never attach exception instances or messages that could expose API keys, credentials, or emails.
            return HealthCheckResult.Unhealthy(
                $"Mail transport '{_transport.TransportName}' health check failed ({ex.GetType().Name}).");
        }
    }
}
