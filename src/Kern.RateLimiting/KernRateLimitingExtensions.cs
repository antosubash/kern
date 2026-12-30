using System.Threading.RateLimiting;
using Kern.RateLimiting.Stores;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.RateLimiting;

public static class KernRateLimitingExtensions
{
    public static IServiceCollection AddKernRateLimiting(
        this IServiceCollection services,
        Action<KernRateLimitingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernRateLimitingOptions options = new();
        configure?.Invoke(options);
        KernRateLimitingValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddSingleton<IRateLimitStore>(sp =>
                new PostgresRateLimitStore(
                    connectionString,
                    sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<IRateLimitStore>(static sp =>
                new InMemoryRateLimitStore(sp.GetRequiredService<TimeProvider>()));
        }

        services.AddRateLimiter(limiterOptions =>
        {
            limiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiterOptions.OnRejected = KernDistributedRateLimiterPolicy.WriteRejectedResponseAsync;

            foreach (KernRateLimitPolicyDefinition policy in options.Policies.Values)
            {
                KernRateLimitPolicyDefinition capturedPolicy = policy;
                limiterOptions.AddPolicy<string>(
                    capturedPolicy.Name,
                    httpContext => CreatePartition(httpContext, capturedPolicy));
            }

            if (options.GlobalPolicy is not null)
            {
                KernRateLimitPolicyDefinition globalPolicy = options.Policies[options.GlobalPolicy];
                PathString[] excludedPaths = [.. options.ExcludedPaths.Select(static p => new PathString(p))];

                limiterOptions.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(
                    httpContext => IsExcludedPath(httpContext.Request.Path, excludedPaths)
                        ? RateLimitPartition.GetNoLimiter("excluded")
                        : CreatePartition(httpContext, globalPolicy));
            }
        });

        return services;
    }

    public static WebApplication UseKernRateLimiting(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseRateLimiter();
        return app;
    }

    private static RateLimitPartition<string> CreatePartition(
        HttpContext httpContext,
        KernRateLimitPolicyDefinition policy)
    {
        IRateLimitStore store = httpContext.RequestServices.GetRequiredService<IRateLimitStore>();
        TimeProvider timeProvider = httpContext.RequestServices.GetRequiredService<TimeProvider>();

        KernDistributedRateLimiterPolicy limiterPolicy = new(policy, store, timeProvider);
        return limiterPolicy.GetPartition(httpContext);
    }

    private static bool IsExcludedPath(PathString path, PathString[] excludedPaths)
    {
        foreach (PathString excluded in excludedPaths)
        {
            if (path.StartsWithSegments(excluded, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
