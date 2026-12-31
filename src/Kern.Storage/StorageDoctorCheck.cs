using Kern.Core.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Kern.Storage;

/// <summary>
/// Configuration sanity check warning when in-memory object storage is active in Production.
/// </summary>
internal sealed class StorageDoctorCheck : IKernDoctorCheck
{
    private readonly IKernStorage _storage;

    public StorageDoctorCheck(IKernStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _storage = storage;
    }

    public string Name => "config:storage_driver";

    public Task<HealthCheckResult> CheckAsync(KernDoctorContext context, CancellationToken cancellationToken = default)
    {
        string driver = _storage.DriverName;
        if (string.Equals(driver, "in-memory", StringComparison.OrdinalIgnoreCase) && context.Environment.IsProduction())
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "Storage driver 'in-memory' is active in Production; files will not persist or share across nodes."));
        }

        return Task.FromResult(HealthCheckResult.Healthy($"Storage driver '{driver}' configured."));
    }
}
