using Kern.Core.Features;
using Kern.Core.Idempotency;
using Kern.Core.Locks;
using Kern.Core.Notifications;
using Kern.Core.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Kern.Core.Health;

internal static class CoreDoctorChecks
{
    public static IReadOnlyList<IKernDoctorCheck> CreateBuiltIns() =>
    [
        new RuntimeRoleDoctorCheck(),
        new HealthEndpointsDoctorCheck(),
        new ShutdownTimeoutDoctorCheck(),
        new InMemoryCoreStoresDoctorCheck(),
    ];

    private sealed class RuntimeRoleDoctorCheck : IKernDoctorCheck
    {
        public string Name => "config:runtime_role";

        public Task<HealthCheckResult> CheckAsync(KernDoctorContext context, CancellationToken cancellationToken = default)
        {
            string roleName = context.Role switch
            {
                KernAppRole.Web => "web",
                KernAppRole.Worker => "worker",
                _ => "all",
            };
            string envName = string.IsNullOrWhiteSpace(context.Environment.EnvironmentName)
                ? "unknown"
                : context.Environment.EnvironmentName;

            return Task.FromResult(HealthCheckResult.Healthy($"Role '{roleName}' in environment '{envName}'."));
        }
    }

    private sealed class HealthEndpointsDoctorCheck : IKernDoctorCheck
    {
        public string Name => "config:health_endpoints";

        public Task<HealthCheckResult> CheckAsync(KernDoctorContext context, CancellationToken cancellationToken = default)
        {
            string? live = context.Options.HealthPath;
            string? ready = context.Options.ReadinessPath;

            if (live is null && ready is null)
            {
                return Task.FromResult(HealthCheckResult.Degraded("Both HealthPath and ReadinessPath are disabled."));
            }

            if (ready is null)
            {
                return Task.FromResult(HealthCheckResult.Degraded($"Liveness '{live}' enabled; ReadinessPath is disabled."));
            }

            if (live is null)
            {
                return Task.FromResult(HealthCheckResult.Degraded($"Readiness '{ready}' enabled; HealthPath is disabled."));
            }

            return Task.FromResult(HealthCheckResult.Healthy($"Liveness '{live}' and readiness '{ready}' configured."));
        }
    }

    private sealed class ShutdownTimeoutDoctorCheck : IKernDoctorCheck
    {
        public string Name => "config:shutdown_timeout";

        public Task<HealthCheckResult> CheckAsync(KernDoctorContext context, CancellationToken cancellationToken = default)
        {
            if (context.Options.ShutdownTimeout is { } timeout && timeout == TimeSpan.Zero && context.Environment.IsProduction())
            {
                return Task.FromResult(HealthCheckResult.Degraded("ShutdownTimeout is zero in Production; graceful drain is disabled."));
            }

            string description = context.Options.ShutdownTimeout is { } configured
                ? $"ShutdownTimeout configured ({configured.TotalSeconds:0.##}s)."
                : "ShutdownTimeout uses host default (30s).";

            return Task.FromResult(HealthCheckResult.Healthy(description));
        }
    }

    private sealed class InMemoryCoreStoresDoctorCheck : IKernDoctorCheck
    {
        public string Name => "config:core_stores";

        public Task<HealthCheckResult> CheckAsync(KernDoctorContext context, CancellationToken cancellationToken = default)
        {
            List<string> inMemory = [];
            CheckStore<IFeatureFlagStore>(context.Services, "features", inMemory);
            CheckStore<ILockStore>(context.Services, "locks", inMemory);
            CheckStore<IIdempotencyStore>(context.Services, "idempotency", inMemory);
            CheckStore<IWebhookStore>(context.Services, "webhooks", inMemory);
            CheckStore<INotificationStore>(context.Services, "notifications", inMemory);

            if (inMemory.Count == 0)
            {
                return Task.FromResult(HealthCheckResult.Healthy("No in-memory core stores registered."));
            }

            string list = string.Join(", ", inMemory);
            if (context.Environment.IsProduction())
            {
                return Task.FromResult(HealthCheckResult.Degraded(
                    $"In-memory store(s) active in Production ({list}); not safe for multi-node deployments."));
            }

            return Task.FromResult(HealthCheckResult.Healthy(
                $"In-memory store(s) active ({list}) in {context.Environment.EnvironmentName}."));
        }

        private static void CheckStore<TService>(IServiceProvider services, string label, List<string> inMemory)
            where TService : class
        {
            TService? implementation = services.GetService<TService>();
            if (implementation is not null
                && implementation.GetType().Name.StartsWith("InMemory", StringComparison.Ordinal))
            {
                inMemory.Add(label);
            }
        }
    }
}
