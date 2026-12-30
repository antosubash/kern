using Kern.Core;
using Kern.RateLimiting.Commands;

namespace Kern.RateLimiting;

/// <summary>
/// Installs distributed fixed-window rate limiting backed by native ASP.NET Core
/// <c>RateLimiter</c> middleware and <see cref="IRateLimitStore"/>, along with rate limit CLI commands.
/// </summary>
public sealed class KernRateLimitingPackage : IKernPackage
{
    private readonly Action<KernRateLimitingOptions>? _configure;

    public KernRateLimitingPackage(Action<KernRateLimitingOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernRateLimitingOptions options = new();
            _configure?.Invoke(options);
            KernRateLimitingValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernRateLimiting(_configure));
        app.ConfigureMiddleware(static webApp => webApp.UseKernRateLimiting());

        app.Commands(
            new RateLimitListCommand(),
            new RateLimitResetCommand(),
            new RateLimitPruneCommand());
    }
}
