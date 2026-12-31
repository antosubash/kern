using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Authorization;

/// <summary>
/// Concise helpers for registering resource-based ASP.NET Core authorization policies and handlers
/// without wrapping <see cref="IAuthorizationService"/>.
/// </summary>
public static class KernResourcePolicyExtensions
{
    /// <summary>
    /// Registers a named resource authorization policy backed by an inline predicate over
    /// <typeparamref name="TResource"/> and ASP.NET Core's <see cref="AuthorizationHandler{TRequirement, TResource}"/>.
    /// </summary>
    public static IServiceCollection AddKernResourcePolicy<TResource>(
        this IServiceCollection services,
        string policyName,
        Func<AuthorizationHandlerContext, TResource, bool> isAllowed,
        bool requireAuthenticated = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        KernAuthorizationValidation.ValidatePolicyName(policyName, nameof(policyName));
        ArgumentNullException.ThrowIfNull(isAllowed);

        services.AddSingleton<IAuthorizationHandler>(
            new DelegateResourceAuthorizationHandler<TResource>(policyName, isAllowed));

        KernResourceRequirement requirement = new(policyName);
        services.AddAuthorizationBuilder()
            .AddPolicy(policyName, policy =>
            {
                if (requireAuthenticated)
                {
                    policy.RequireAuthenticatedUser();
                }

                policy.AddRequirements(requirement);
            });

        return services;
    }

    /// <summary>
    /// Registers a named resource authorization policy backed by a scoped
    /// <see cref="IAuthorizationHandler"/> implementation (such as
    /// <see cref="AuthorizationHandler{TRequirement, TResource}"/>) and requirement instance.
    /// </summary>
    public static IServiceCollection AddKernResourcePolicy<TRequirement, THandler>(
        this IServiceCollection services,
        string policyName,
        TRequirement requirement,
        bool requireAuthenticated = true)
        where TRequirement : class, IAuthorizationRequirement
        where THandler : class, IAuthorizationHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        KernAuthorizationValidation.ValidatePolicyName(policyName, nameof(policyName));
        ArgumentNullException.ThrowIfNull(requirement);

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAuthorizationHandler, THandler>());

        services.AddAuthorizationBuilder()
            .AddPolicy(policyName, policy =>
            {
                if (requireAuthenticated)
                {
                    policy.RequireAuthenticatedUser();
                }

                policy.AddRequirements(requirement);
            });

        return services;
    }
}
