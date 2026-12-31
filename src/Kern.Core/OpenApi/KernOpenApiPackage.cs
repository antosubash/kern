using Kern.Core.OpenApi.Commands;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Core.OpenApi;

/// <summary>
/// Tracks idempotent registration of <see cref="KernOpenApiPackage"/> options across calls.
/// </summary>
public sealed class KernOpenApiBuilder
{
    public KernOpenApiOptions Options { get; } = new();

    public bool Registered { get; set; }
}

/// <summary>
/// Opt-in package exposing OpenAPI 3.1 documents for API routes using built-in
/// <c>Microsoft.AspNetCore.OpenApi</c>, Kern schema/operation transformers, fail-closed
/// Production exposure, and the <c>openapi:export</c> CLI command.
/// </summary>
public sealed class KernOpenApiPackage : IKernPackage
{
    private readonly Action<KernOpenApiOptions>? _configure;

    public KernOpenApiPackage(Action<KernOpenApiOptions>? configure = null) =>
        _configure = configure;

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernOpenApiBuilder builder = app.Builder<KernOpenApiBuilder>();
        _configure?.Invoke(builder.Options);

        if (builder.Registered)
        {
            return;
        }

        builder.Registered = true;

        app.OnAfterRegister(registrar =>
        {
            foreach (string error in KernOpenApiValidator.CollectErrors(builder.Options))
            {
                registrar.AddProblem(error);
            }
        });

        app.ConfigureServices(services =>
        {
            string? defaultTitle = app.Environment?.ApplicationName;
            services.AddKernOpenApi(builder.Options, defaultTitle);
        });

        app.Bare(endpoints => endpoints.MapKernOpenApi(builder.Options, app.Environment));
        app.Commands(new OpenApiExportCommand());
    }
}
