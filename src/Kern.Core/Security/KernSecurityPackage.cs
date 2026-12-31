using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Security;

/// <summary>
/// Dependency injection and middleware extensions for <see cref="KernSecurityPackage"/>.
/// </summary>
public static class KernSecurityExtensions
{
    public static IServiceCollection AddKernSecurity(
        this IServiceCollection services,
        Action<KernSecurityHeadersOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernSecurityHeadersOptions options = new();
        configure?.Invoke(options);
        KernSecurityValidator.Validate(options);

        services.AddSingleton(options);
        services.TryAddSingleton<IKernCspNonceAccessor, KernCspNonce>();

        if (options.CorsPolicies.Count > 0)
        {
            services.AddCors(cors =>
            {
                foreach (KernCorsPolicyOptions policy in options.CorsPolicies)
                {
                    cors.AddPolicy(policy.Name, builder =>
                    {
                        if (policy.AllowAnyOrigin)
                        {
                            builder.AllowAnyOrigin();
                        }
                        else
                        {
                            builder.WithOrigins([.. policy.AllowedOrigins]);
                        }

                        if (policy.AllowedMethods.Count > 0)
                        {
                            builder.WithMethods([.. policy.AllowedMethods]);
                        }

                        if (policy.AllowedHeaders.Count > 0)
                        {
                            builder.WithHeaders([.. policy.AllowedHeaders]);
                        }

                        if (policy.ExposedHeaders.Count > 0)
                        {
                            builder.WithExposedHeaders([.. policy.ExposedHeaders]);
                        }

                        if (policy.AllowCredentials)
                        {
                            builder.AllowCredentials();
                        }

                        if (policy.PreflightMaxAge.HasValue)
                        {
                            builder.SetPreflightMaxAge(policy.PreflightMaxAge.Value);
                        }
                    });
                }

                if (!string.IsNullOrWhiteSpace(options.DefaultCorsPolicyName))
                {
                    cors.DefaultPolicyName = options.DefaultCorsPolicyName;
                }
            });
        }

        return services;
    }

    public static IApplicationBuilder UseKernSecurityHeaders(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<KernSecurityHeadersMiddleware>();
    }
}

/// <summary>
/// Installs fail-closed HTTP security headers, per-request CSP nonces, and strictly validated
/// ASP.NET Core CORS policies.
/// </summary>
public sealed class KernSecurityPackage : IKernPackage
{
    private readonly Action<KernSecurityHeadersOptions>? _configure;

    public KernSecurityPackage(Action<KernSecurityHeadersOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernSecurityHeadersOptions options = new();
            _configure?.Invoke(options);
            KernSecurityValidator.Validate(options);
        });

        app.ConfigureServices(services => services.AddKernSecurity(_configure));
        app.ConfigureMiddleware(webApp =>
        {
            KernSecurityHeadersOptions? options = webApp.Services.GetService<KernSecurityHeadersOptions>();
            webApp.UseKernSecurityHeaders();
            if (options is not null && options.CorsPolicies.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(options.DefaultCorsPolicyName))
                {
                    webApp.UseCors(options.DefaultCorsPolicyName);
                }
                else
                {
                    webApp.UseCors();
                }
            }
        });
    }
}
