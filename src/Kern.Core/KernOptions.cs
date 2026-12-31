using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core;

public sealed class KernOptions
{
    public string AppName { get; set; } = "Kern";

    public string? HealthPath { get; set; } = "/up";

    public string? ReadinessPath { get; set; } = "/ready";

    public bool EnableRazorComponents { get; set; } = true;

    public bool EnableStaticAssets { get; set; } = true;

    public KernAppRole Role { get; set; } = KernAppRole.All;

    public TimeSpan? ShutdownTimeout { get; set; }

    public IConfiguration? Configuration { get; set; }

    public IList<IKernPackage> Packages { get; } = [];

    public Action<KernPackageRegistrar>? Register { get; set; }

    public Action<WebApplicationBuilder>? ConfigureBuilder { get; set; }

    public Action<IServiceCollection>? ConfigureServices { get; set; }

    public Action<WebApplication>? ConfigureMiddleware { get; set; }

    public KernRouteOptions Routes { get; } = new();

    public Authorization.KernAuthorizationOptions Authorization { get; } = new();

    public IList<IKernCommand> Commands { get; } = [];

    public TimeProvider? TimeProvider { get; set; }

    public IAnsiConsole? Console { get; set; }
}

public sealed class KernRouteOptions
{
    public Action<IEndpointRouteBuilder>? Web { get; set; }

    public Action<IEndpointRouteBuilder>? Api { get; set; }

    public Action<IEndpointRouteBuilder>? Bare { get; set; }

    public string ApiPrefix { get; set; } = "/api";

    public IList<Routing.KernDeclaredRoute> DeclaredRoutes { get; } = [];

    public KernRouteOptions DeclareRoutes(IEnumerable<Routing.KernDeclaredRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        foreach (Routing.KernDeclaredRoute route in routes)
        {
            DeclaredRoutes.Add(route);
        }

        return this;
    }
}
