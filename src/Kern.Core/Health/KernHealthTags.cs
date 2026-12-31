namespace Kern.Core.Health;

/// <summary>
/// Well-known ASP.NET Core health check tags separating cheap liveness probes from dependency readiness checks.
/// </summary>
public static class KernHealthTags
{
    /// <summary>
    /// Tag for lightweight process liveness checks executed by the <c>HealthPath</c> (<c>/up</c>) endpoint.
    /// </summary>
    public const string Live = "live";

    /// <summary>
    /// Tag for backing-service connectivity and migration checks executed by <c>ReadinessPath</c> (<c>/ready</c>) and <c>doctor</c>.
    /// </summary>
    public const string Ready = "ready";
}
