using Microsoft.AspNetCore.Authorization;

namespace Kern.Core.Authorization;

/// <summary>
/// Requirement identifying a named Kern resource authorization policy evaluated via
/// ASP.NET Core's <see cref="IAuthorizationService"/>.
/// </summary>
public sealed record KernResourceRequirement(string PolicyName) : IAuthorizationRequirement;

internal sealed class DelegateResourceAuthorizationHandler<TResource>
    : AuthorizationHandler<KernResourceRequirement, TResource>
{
    private readonly string _policyName;
    private readonly Func<AuthorizationHandlerContext, TResource, bool> _isAllowed;

    public DelegateResourceAuthorizationHandler(
        string policyName,
        Func<AuthorizationHandlerContext, TResource, bool> isAllowed)
    {
        _policyName = policyName;
        _isAllowed = isAllowed;
    }

    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        KernResourceRequirement requirement,
        TResource resource)
    {
        if (requirement is null
            || resource is null
            || !string.Equals(requirement.PolicyName, _policyName, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        if (_isAllowed(context, resource))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
