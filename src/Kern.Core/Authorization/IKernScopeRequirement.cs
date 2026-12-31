namespace Kern.Core.Authorization;

/// <summary>
/// Marker contract implemented by authorization requirements that declare API bearer token scopes,
/// allowing metadata consumers such as <c>Kern.Core.OpenApi</c> to document required scopes without
/// coupling <c>Kern.Core</c> to <c>Kern.Auth</c>.
/// </summary>
public interface IKernScopeRequirement
{
    IReadOnlyList<string> Scopes { get; }

    bool RequireApiTokenOnly { get; }
}
