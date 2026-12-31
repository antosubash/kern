using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Kern.Core.Health;

/// <summary>
/// Context passed to <see cref="IKernDoctorCheck"/> implementations during <c>doctor</c> execution.
/// </summary>
public sealed class KernDoctorContext
{
    public KernDoctorContext(
        IServiceProvider services,
        IHostEnvironment environment,
        IConfiguration configuration,
        KernOptions options,
        KernAppRole role)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);

        Services = services;
        Environment = environment;
        Configuration = configuration;
        Options = options;
        Role = role;
    }

    public IServiceProvider Services { get; }

    public IHostEnvironment Environment { get; }

    public IConfiguration Configuration { get; }

    public KernOptions Options { get; }

    public KernAppRole Role { get; }
}

/// <summary>
/// Extensible configuration sanity or diagnostic check executed by the built-in <c>doctor</c> command.
/// Implementations must never return secrets, connection strings, tokens, or emails (Rule 14).
/// </summary>
public interface IKernDoctorCheck
{
    string Name { get; }

    Task<HealthCheckResult> CheckAsync(KernDoctorContext context, CancellationToken cancellationToken = default);
}
