using Kern.Core.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Inertia;

public static partial class Inertia
{
    private const int _maxCanActionLength = 128;
    private const int _maxCanEntries = 64;

    /// <summary>
    /// Evaluates a single ASP.NET Core authorization policy (optionally against a resource instance)
    /// and exposes the resulting boolean flag as an Inertia prop.
    /// </summary>
    public static InertiaProp Can(string policyName, object? resource = null)
    {
        KernAuthorizationValidation.ValidatePolicyName(policyName, nameof(policyName));

        return new InertiaProp(
            InertiaPropLoad.Eager,
            async (httpContext, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                IAuthorizationService authorizationService =
                    httpContext.RequestServices.GetRequiredService<IAuthorizationService>();
                AuthorizationResult result = await authorizationService.AuthorizeAsync(
                    httpContext.User,
                    resource,
                    policyName);
                return result.Succeeded;
            });
    }

    /// <summary>
    /// Evaluates a single ASP.NET Core authorization policy against a resource resolved per request.
    /// Fails closed (returns <see langword="false"/>) when <paramref name="resourceFactory"/> returns <see langword="null"/>.
    /// </summary>
    public static InertiaProp Can(string policyName, Func<HttpContext, object?> resourceFactory)
    {
        KernAuthorizationValidation.ValidatePolicyName(policyName, nameof(policyName));
        ArgumentNullException.ThrowIfNull(resourceFactory);

        return new InertiaProp(
            InertiaPropLoad.Eager,
            async (httpContext, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                object? resource = resourceFactory(httpContext);
                if (resource is null)
                {
                    return false;
                }

                IAuthorizationService authorizationService =
                    httpContext.RequestServices.GetRequiredService<IAuthorizationService>();
                AuthorizationResult result = await authorizationService.AuthorizeAsync(
                    httpContext.User,
                    resource,
                    policyName);
                return result.Succeeded;
            });
    }

    /// <summary>
    /// Evaluates a map of client action keys to ASP.NET Core policy names and shares only
    /// <c>{ actionKey: boolean }</c> flags with the Inertia page (never leaking policy names).
    /// </summary>
    public static InertiaProp Can(IDictionary<string, string> policies)
    {
        KeyValuePair<string, string>[] snapshot = ValidateAndSnapshotPolicies(policies, nameof(policies));
        return CreateCanMapProp(static _ => null, requireResource: false, snapshot);
    }

    /// <summary>
    /// Evaluates a map of client action keys to ASP.NET Core policy names against <paramref name="resource"/>
    /// and shares only <c>{ actionKey: boolean }</c> flags with the Inertia page.
    /// </summary>
    public static InertiaProp Can(object resource, IDictionary<string, string> policies)
    {
        ArgumentNullException.ThrowIfNull(resource);
        KeyValuePair<string, string>[] snapshot = ValidateAndSnapshotPolicies(policies, nameof(policies));
        return CreateCanMapProp(_ => resource, requireResource: true, snapshot);
    }

    /// <summary>
    /// Evaluates a map of client action keys to ASP.NET Core policy names against a resource resolved per request.
    /// Fails closed (all flags <see langword="false"/>) when <paramref name="resourceFactory"/> returns <see langword="null"/>.
    /// </summary>
    public static InertiaProp Can(Func<HttpContext, object?> resourceFactory, IDictionary<string, string> policies)
    {
        ArgumentNullException.ThrowIfNull(resourceFactory);
        KeyValuePair<string, string>[] snapshot = ValidateAndSnapshotPolicies(policies, nameof(policies));
        return CreateCanMapProp(resourceFactory, requireResource: true, snapshot);
    }

    private static InertiaProp CreateCanMapProp(
        Func<HttpContext, object?> resourceFactory,
        bool requireResource,
        KeyValuePair<string, string>[] snapshot)
    {
        return new InertiaProp(
            InertiaPropLoad.Eager,
            async (httpContext, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                object? resource = resourceFactory(httpContext);
                Dictionary<string, bool> capabilities = new(snapshot.Length, StringComparer.Ordinal);

                if (requireResource && resource is null)
                {
                    foreach (KeyValuePair<string, string> entry in snapshot)
                    {
                        capabilities[entry.Key] = false;
                    }

                    return capabilities;
                }

                IAuthorizationService authorizationService =
                    httpContext.RequestServices.GetRequiredService<IAuthorizationService>();

                foreach (KeyValuePair<string, string> entry in snapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AuthorizationResult result = await authorizationService.AuthorizeAsync(
                        httpContext.User,
                        resource,
                        entry.Value);
                    capabilities[entry.Key] = result.Succeeded;
                }

                return capabilities;
            });
    }

    private static KeyValuePair<string, string>[] ValidateAndSnapshotPolicies(
        IDictionary<string, string> policies,
        string paramName)
    {
        ArgumentNullException.ThrowIfNull(policies, paramName);

        if (policies.Count == 0)
        {
            throw new ArgumentException("At least one capability policy mapping must be specified.", paramName);
        }

        if (policies.Count > _maxCanEntries)
        {
            throw new ArgumentException(
                $"Capability policy map must not exceed {_maxCanEntries} entries.",
                paramName);
        }

        KeyValuePair<string, string>[] snapshot = new KeyValuePair<string, string>[policies.Count];
        HashSet<string> seen = new(StringComparer.Ordinal);
        int index = 0;

        foreach (KeyValuePair<string, string> entry in policies)
        {
            if (string.IsNullOrWhiteSpace(entry.Key)
                || entry.Key.Length > _maxCanActionLength
                || entry.Key.Any(char.IsControl)
                || !string.Equals(entry.Key, entry.Key.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Invalid capability action key '{entry.Key}'. Keys must be non-blank, <= {_maxCanActionLength} chars, and contain no control chars or surrounding whitespace.",
                    paramName);
            }

            if (!seen.Add(entry.Key))
            {
                throw new ArgumentException(
                    $"Duplicate capability action key '{entry.Key}'.",
                    paramName);
            }

            KernAuthorizationValidation.ValidatePolicyName(entry.Value, paramName);
            snapshot[index++] = new KeyValuePair<string, string>(entry.Key, entry.Value);
        }

        return snapshot;
    }
}
