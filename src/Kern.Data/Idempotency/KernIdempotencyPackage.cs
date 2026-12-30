using Kern.Core;
using Kern.Core.Idempotency;
using Kern.Core.Idempotency.Commands;
using Microsoft.AspNetCore.Builder;

namespace Kern.Data.Idempotency;

/// <summary>
/// Installs multi-node HTTP <c>Idempotency-Key</c> support backed by PostgreSQL
/// (<see cref="PostgresIdempotencyStore"/>) or <see cref="InMemoryIdempotencyStore"/> for local dev/tests,
/// along with the <c>idempotency:prune</c> CLI command.
/// </summary>
public sealed class KernIdempotencyPackage : IKernPackage
{
    private readonly Action<KernIdempotencyOptions>? _configure;

    public KernIdempotencyPackage(Action<KernIdempotencyOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernIdempotencyOptions options = new();
            _configure?.Invoke(options);
            KernIdempotencyDataValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernIdempotency(_configure));
        app.ConfigureMiddleware(static webApp => webApp.UseMiddleware<KernIdempotencyBufferingMiddleware>());
        app.Commands(new IdempotencyPruneCommand());
    }
}
