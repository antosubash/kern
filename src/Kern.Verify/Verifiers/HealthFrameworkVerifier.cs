using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Kern.Verify.Verifiers;

public sealed class HealthFrameworkVerifier : IKernVerifier
{
    public string Feature => "framework";

    public string Name => "framework:health";

    public string Description => "Verifies registered health checks and the HTTP health endpoint";

    public VerifyCategory Category => VerifyCategory.Framework;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        List<string> failures = [];

        HealthCheckService? healthService = context.Services.GetService<HealthCheckService>();
        if (healthService is not null)
        {
            HealthReport report = await healthService.CheckHealthAsync(cancellationToken);
            context.Evidence.Add("healthStatus", report.Status.ToString());
            context.Evidence.Add("healthEntries", report.Entries.Count);

            if (report.Status != HealthStatus.Healthy)
            {
                string unhealthy = string.Join(
                    ", ",
                    report.Entries
                        .Where(static entry => entry.Value.Status != HealthStatus.Healthy)
                        .Select(static entry => $"{entry.Key}={entry.Value.Status}"));
                failures.Add($"HealthCheckService reported {report.Status} ({unhealthy}).");
            }
        }

        string? healthPath = context.AppOptions.HealthPath;
        if (!string.IsNullOrWhiteSpace(healthPath))
        {
            using HttpResponseMessage response = await context.Http.GetAsync(
                new Uri(healthPath, UriKind.Relative),
                cancellationToken);
            context.Evidence.Add("healthPath", healthPath);
            context.Evidence.Add("healthHttpStatus", (int)response.StatusCode);

            if (response.StatusCode != HttpStatusCode.OK)
            {
                failures.Add($"GET {healthPath} returned {(int)response.StatusCode} instead of 200.");
            }
        }

        string? readinessPath = context.AppOptions.ReadinessPath;
        if (!string.IsNullOrWhiteSpace(readinessPath))
        {
            using HttpResponseMessage readyResponse = await context.Http.GetAsync(
                new Uri(readinessPath, UriKind.Relative),
                cancellationToken);
            context.Evidence.Add("readinessPath", readinessPath);
            context.Evidence.Add("readinessHttpStatus", (int)readyResponse.StatusCode);

            if (readyResponse.StatusCode != HttpStatusCode.OK)
            {
                failures.Add($"GET {readinessPath} returned {(int)readyResponse.StatusCode} instead of 200.");
            }
        }

        return failures.Count == 0
            ? VerifyOutcome.Pass("Health checks and endpoints are healthy.")
            : VerifyOutcome.Fail(string.Join(" ", failures));
    }
}
