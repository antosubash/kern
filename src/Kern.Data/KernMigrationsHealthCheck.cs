using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Kern.Data;

/// <summary>
/// Readiness health check verifying no EF Core migrations are pending without exposing
/// connection strings, credentials, or raw exception messages (Rule 14).
/// </summary>
internal sealed class KernMigrationsHealthCheck<TContext> : IHealthCheck
    where TContext : DbContext
{
    private readonly IServiceScopeFactory _scopeFactory;

    public KernMigrationsHealthCheck(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            TContext db = scope.ServiceProvider.GetRequiredService<TContext>();

            IEnumerable<string> pending = await db.Database.GetPendingMigrationsAsync(cancellationToken);
            int pendingCount = pending is ICollection<string> collection ? collection.Count : pending.Count();

            return pendingCount == 0
                ? HealthCheckResult.Healthy("Database schema is up to date.")
                : HealthCheckResult.Unhealthy($"{pendingCount} pending EF Core migration(s). Run db:migrate.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            // Never attach exception instances or messages that could expose connection strings or credentials.
            return HealthCheckResult.Unhealthy($"Migration check failed ({ex.GetType().Name}).");
        }
    }
}
