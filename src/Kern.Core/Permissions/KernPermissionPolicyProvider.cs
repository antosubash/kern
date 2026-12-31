using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Kern.Core.Permissions;

/// <summary>
/// Matching mode for a multi-permission authorization requirement.
/// </summary>
public enum PermissionMatchMode
{
    All = 0,
    Any = 1,
}

/// <summary>
/// ASP.NET Core <see cref="IAuthorizationRequirement"/> representing one or more strongly-typed permissions.
/// </summary>
public sealed class KernPermissionRequirement : IAuthorizationRequirement
{
    public KernPermissionRequirement(
        PermissionMatchMode mode,
        IReadOnlyList<KernPermission> permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        if (permissions.Count == 0)
        {
            throw new ArgumentException("At least one permission is required.", nameof(permissions));
        }

        Mode = mode;
        Permissions = permissions;
    }

    public PermissionMatchMode Mode { get; }

    public IReadOnlyList<KernPermission> Permissions { get; }
}

/// <summary>
/// Encodes and decodes internal ASP.NET Core policy names for strongly-typed permission requirements.
/// </summary>
public static class KernPermissionPolicyName
{
    public static bool IsPermissionPolicyName(string? policyName) =>
        !string.IsNullOrEmpty(policyName)
        && (policyName.StartsWith(KernPermissionsConstants.PolicyPrefix, StringComparison.Ordinal)
            || policyName.StartsWith(KernPermissionsConstants.AnyPolicyPrefix, StringComparison.Ordinal)
            || policyName.StartsWith(KernPermissionsConstants.AllPolicyPrefix, StringComparison.Ordinal));

    public static string For(KernPermission permission)
    {
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));
        return KernPermissionsConstants.PolicyPrefix + permission.Name;
    }

    public static string ForAny(ReadOnlySpan<KernPermission> permissions)
    {
        string[] names = ValidateAndDeduplicate(permissions, nameof(permissions));
        return KernPermissionsConstants.AnyPolicyPrefix + string.Join(',', names);
    }

    public static string ForAll(ReadOnlySpan<KernPermission> permissions)
    {
        string[] names = ValidateAndDeduplicate(permissions, nameof(permissions));
        return KernPermissionsConstants.AllPolicyPrefix + string.Join(',', names);
    }

    public static bool TryParse(
        string policyName,
        KernPermissionsOptions options,
        out PermissionMatchMode mode,
        out KernPermission[] permissions)
    {
        ArgumentNullException.ThrowIfNull(options);

        mode = PermissionMatchMode.All;
        permissions = [];

        if (string.IsNullOrEmpty(policyName))
        {
            return false;
        }

        if (policyName.StartsWith(KernPermissionsConstants.PolicyPrefix, StringComparison.Ordinal))
        {
            string raw = policyName[KernPermissionsConstants.PolicyPrefix.Length..];
            if (!options.TryParseDeclaredPermission(raw, out KernPermission parsed))
            {
                return false;
            }

            mode = PermissionMatchMode.All;
            permissions = [parsed];
            return true;
        }

        string? listPayload = null;
        if (policyName.StartsWith(KernPermissionsConstants.AnyPolicyPrefix, StringComparison.Ordinal))
        {
            mode = PermissionMatchMode.Any;
            listPayload = policyName[KernPermissionsConstants.AnyPolicyPrefix.Length..];
        }
        else if (policyName.StartsWith(KernPermissionsConstants.AllPolicyPrefix, StringComparison.Ordinal))
        {
            mode = PermissionMatchMode.All;
            listPayload = policyName[KernPermissionsConstants.AllPolicyPrefix.Length..];
        }

        if (string.IsNullOrEmpty(listPayload))
        {
            return false;
        }

        string[] segments = listPayload.Split(',', StringSplitOptions.None);
        KernPermission[] parsedList = new KernPermission[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            if (!options.TryParseDeclaredPermission(segments[i], out KernPermission parsed))
            {
                return false;
            }

            parsedList[i] = parsed;
        }

        permissions = parsedList;
        return true;
    }

    private static string[] ValidateAndDeduplicate(ReadOnlySpan<KernPermission> permissions, string paramName)
    {
        if (permissions.IsEmpty)
        {
            throw new ArgumentException("At least one permission must be specified.", paramName);
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> ordered = new(permissions.Length);
        for (int i = 0; i < permissions.Length; i++)
        {
            KernPermissionValidation.ValidatePermission(permissions[i], paramName);
            if (seen.Add(permissions[i].Name))
            {
                ordered.Add(permissions[i].Name);
            }
        }

        ordered.Sort(StringComparer.Ordinal);
        return [.. ordered];
    }
}

/// <summary>
/// ASP.NET Core <see cref="IAuthorizationPolicyProvider"/> that resolves declared Kern permission
/// policies and delegates all other policies to <see cref="DefaultAuthorizationPolicyProvider"/>.
/// </summary>
public sealed class KernPermissionPolicyProvider : IAuthorizationPolicyProvider
{
    private readonly DefaultAuthorizationPolicyProvider _fallback;
    private readonly KernPermissionsOptions _options;

    public KernPermissionPolicyProvider(
        IOptions<AuthorizationOptions> authorizationOptions,
        KernPermissionsOptions permissionsOptions)
    {
        ArgumentNullException.ThrowIfNull(authorizationOptions);
        ArgumentNullException.ThrowIfNull(permissionsOptions);

        _fallback = new DefaultAuthorizationPolicyProvider(authorizationOptions);
        _options = permissionsOptions;
    }

    public Task<AuthorizationPolicy> GetDefaultPolicyAsync() =>
        _fallback.GetDefaultPolicyAsync();

    public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() =>
        _fallback.GetFallbackPolicyAsync();

    public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (KernPermissionPolicyName.TryParse(
                policyName,
                _options,
                out PermissionMatchMode mode,
                out KernPermission[] permissions))
        {
            AuthorizationPolicy policy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .AddRequirements(new KernPermissionRequirement(mode, permissions))
                .Build();
            return Task.FromResult<AuthorizationPolicy?>(policy);
        }

        return _fallback.GetPolicyAsync(policyName);
    }
}

/// <summary>
/// Evaluates <see cref="KernPermissionRequirement"/> using <see cref="IKernPermissionEvaluator"/>.
/// </summary>
public sealed class KernPermissionAuthorizationHandler : AuthorizationHandler<KernPermissionRequirement>
{
    private readonly IKernPermissionEvaluator _evaluator;

    public KernPermissionAuthorizationHandler(IKernPermissionEvaluator evaluator)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        _evaluator = evaluator;
    }

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        KernPermissionRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        bool allowed = requirement.Permissions.Count == 1
            ? await _evaluator.HasAsync(context.User, requirement.Permissions[0])
            : requirement.Mode == PermissionMatchMode.Any
                ? await _evaluator.HasAnyAsync(context.User, requirement.Permissions.ToArray())
                : await _evaluator.HasAllAsync(context.User, requirement.Permissions.ToArray());

        if (allowed)
        {
            context.Succeed(requirement);
        }
    }
}
