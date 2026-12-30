using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Kern.Storage;

/// <summary>
/// Health check verifying object storage connectivity without leaking credentials,
/// endpoints, or raw provider exception details (Rule 14).
/// </summary>
public sealed class KernStorageHealthCheck : IHealthCheck
{
    private readonly IKernStorage _storage;

    public KernStorageHealthCheck(IKernStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _storage = storage;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _storage.CheckHealthAsync(cancellationToken);
            return HealthCheckResult.Healthy($"Storage driver '{_storage.DriverName}' is reachable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Health checks must catch arbitrary provider failures and return a redacted Unhealthy status (Rule 14).
        catch (Exception)
#pragma warning restore CA1031
        {
            // Never propagate provider exception messages that may contain credentials or signed URLs.
            return HealthCheckResult.Unhealthy($"Storage driver '{_storage.DriverName}' health check failed.");
        }
    }
}
