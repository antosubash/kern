using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Kern.Redis;

/// <summary>
/// Health check verifying Redis connectivity via <c>PING</c> without leaking
/// connection strings, hosts, passwords, or raw exception messages (Rule 14).
/// </summary>
public sealed class KernRedisHealthCheck : IHealthCheck
{
    private readonly IConnectionMultiplexer _connection;

    public KernRedisHealthCheck(IConnectionMultiplexer connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _connection = connection;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = await _connection.GetDatabase().PingAsync().WaitAsync(cancellationToken);
            return HealthCheckResult.Healthy("Redis connection is healthy.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Health checks must catch arbitrary transport failures and return a redacted Unhealthy status (Rule 14).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Never attach exception instances or messages that could expose endpoints or credentials.
            return HealthCheckResult.Unhealthy($"Redis connection failed ({ex.GetType().Name}).");
        }
    }
}
