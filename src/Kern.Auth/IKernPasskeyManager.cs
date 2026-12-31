using Microsoft.AspNetCore.Http;

namespace Kern.Auth;

public interface IKernPasskeyManager
{
    Task<PasskeyOptionsResult> BeginRegistrationAsync(
        HttpContext httpContext,
        string userId,
        string userName,
        string displayName,
        CancellationToken cancellationToken = default);

    Task<PasskeyRegistrationOutcome> CompleteRegistrationAsync(
        HttpContext httpContext,
        string userId,
        string challengeHandle,
        string credentialJson,
        string? passkeyName = null,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default);

    Task<PasskeyOptionsResult> BeginAssertionAsync(
        HttpContext httpContext,
        string? userId = null,
        CancellationToken cancellationToken = default);

    Task<PasskeyAssertionOutcome> CompleteAssertionAsync(
        HttpContext httpContext,
        string challengeHandle,
        string credentialJson,
        string? expectedUserId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PasskeySummary>> ListAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveAsync(
        string userId,
        byte[] credentialId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default);
}
