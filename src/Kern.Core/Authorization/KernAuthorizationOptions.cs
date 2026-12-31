namespace Kern.Core.Authorization;

/// <summary>
/// Declares authorization policy names that must be registered before the first request is served.
/// Policies attached to endpoint metadata via <c>.RequireAuthorization("name")</c> are validated automatically.
/// </summary>
public sealed class KernAuthorizationOptions
{
    public IList<string> RequiredPolicies { get; } = [];

    /// <summary>
    /// Registers one or more policy names (for example, resource policies evaluated via
    /// <c>IAuthorizationService</c> or <c>Inertia.Can</c>) to be verified at startup.
    /// </summary>
    public KernAuthorizationOptions RequirePolicies(params string[] policyNames)
    {
        ArgumentNullException.ThrowIfNull(policyNames);

        for (int index = 0; index < policyNames.Length; index++)
        {
            string policyName = policyNames[index];
            KernAuthorizationValidation.ValidatePolicyName(policyName, nameof(policyNames));
            RequiredPolicies.Add(policyName);
        }

        return this;
    }
}
