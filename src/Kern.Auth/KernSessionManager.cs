using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Kern.Core.Diagnostics;
using Kern.Realtime;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Kern.Auth;

public sealed class KernSessionManager : IKernSessionManager
{
    private readonly IAuthSessionStore _store;
    private readonly KernAuthOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IKernRealtimeRevoker? _realtimeRevoker;

    public KernSessionManager(
        IAuthSessionStore store,
        KernAuthOptions options,
        TimeProvider timeProvider,
        IKernRealtimeRevoker? realtimeRevoker = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _options = options;
        _timeProvider = timeProvider;
        _realtimeRevoker = realtimeRevoker;
    }

    public async Task<Guid> SignInAsync(
        HttpContext httpContext,
        ClaimsPrincipal principal,
        AuthenticationProperties? properties = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(principal);
        cancellationToken.ThrowIfCancellationRequested();

        string? userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException(
                "Principal must contain a non-empty NameIdentifier claim.",
                nameof(principal));
        }

        Guid sessionId = Guid.CreateVersion7();
        ClaimsPrincipal stampedPrincipal = StampSessionId(principal, sessionId);

        AuthenticationProperties effectiveProperties = properties is null
            ? new AuthenticationProperties()
            : new AuthenticationProperties(
                new Dictionary<string, string?>(properties.Items, StringComparer.Ordinal),
                new Dictionary<string, object?>(properties.Parameters, StringComparer.Ordinal));

        effectiveProperties.ExpiresUtc ??= _timeProvider.GetUtcNow().Add(_options.SessionLifetime);

        await httpContext.SignInAsync(
            KernAuthDefaults.AuthenticationScheme,
            stampedPrincipal,
            effectiveProperties);

        RecordAuthAction("sign_in");
        return sessionId;
    }

    public async Task SignOutAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        cancellationToken.ThrowIfCancellationRequested();

        string? sessionId = httpContext.User.FindFirstValue(KernAuthDefaults.SessionIdClaimType);

        await httpContext.SignOutAsync(KernAuthDefaults.AuthenticationScheme);

        if (!string.IsNullOrWhiteSpace(sessionId) && _realtimeRevoker is not null)
        {
            await _realtimeRevoker.RevokeSessionAsync(sessionId, cancellationToken);
        }

        RecordAuthAction("sign_out");
    }

    public async Task<bool> RevokeSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must not be empty.", nameof(sessionId));
        }

        await _store.EnsureSchemaAsync(cancellationToken);

        bool revoked = await _store.RevokeByIdAsync(sessionId, cancellationToken);
        if (revoked)
        {
            if (_realtimeRevoker is not null)
            {
                await _realtimeRevoker.RevokeSessionAsync(
                    sessionId.ToString("D", CultureInfo.InvariantCulture),
                    cancellationToken);
            }

            RecordAuthAction("revoke_session");
        }

        return revoked;
    }

    public async Task<int> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        await _store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<Guid> revokedIds = await _store.RevokeAllForUserAsync(userId, cancellationToken);
        if (revokedIds.Count > 0)
        {
            if (_realtimeRevoker is not null)
            {
                await _realtimeRevoker.RevokeUserAsync(userId, cancellationToken);
            }

            RecordAuthAction("revoke_user");
        }

        return revokedIds.Count;
    }

    public async Task<IReadOnlyList<AuthSessionSummary>> ListActiveSessionsAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        await _store.EnsureSchemaAsync(cancellationToken);
        return await _store.ListActiveAsync(userId, limit, cancellationToken);
    }

    private static void RecordAuthAction(string action)
    {
        using Activity? activity = KernDiagnostics.AuthSource.StartActivity($"kern.auth.{action}");
        activity?.SetTag("kern.auth.action", action);

        TagList tags = new() { { "kern.auth.action", action } };
        KernDiagnostics.AuthEvents.Add(1, tags);
    }

    internal static ClaimsPrincipal StampSessionId(ClaimsPrincipal principal, Guid sessionId)
    {
        ArgumentNullException.ThrowIfNull(principal);

        ClaimsIdentity? primaryIdentity = principal.Identity as ClaimsIdentity;
        List<ClaimsIdentity> clonedIdentities = [];
        bool stampedPrimary = false;

        foreach (ClaimsIdentity identity in principal.Identities)
        {
            // Strip any pre-existing session ID claim across all identities to prevent session fixation.
            IEnumerable<Claim> filteredClaims = identity.Claims
                .Where(static claim => !string.Equals(
                    claim.Type,
                    KernAuthDefaults.SessionIdClaimType,
                    StringComparison.Ordinal));

            bool isPrimary = !stampedPrimary && (primaryIdentity is null || ReferenceEquals(identity, primaryIdentity));
            string? authType = identity.AuthenticationType;
            if (isPrimary && string.IsNullOrWhiteSpace(authType))
            {
                authType = KernAuthDefaults.AuthenticationScheme;
            }

            ClaimsIdentity clone = new(
                filteredClaims,
                authType,
                identity.NameClaimType,
                identity.RoleClaimType);

            if (isPrimary)
            {
                clone.AddClaim(new Claim(
                    KernAuthDefaults.SessionIdClaimType,
                    sessionId.ToString("D", CultureInfo.InvariantCulture)));
                stampedPrimary = true;
            }

            clonedIdentities.Add(clone);
        }

        if (!stampedPrimary)
        {
            ClaimsIdentity fallbackIdentity = new(KernAuthDefaults.AuthenticationScheme);
            fallbackIdentity.AddClaim(new Claim(
                KernAuthDefaults.SessionIdClaimType,
                sessionId.ToString("D", CultureInfo.InvariantCulture)));
            clonedIdentities.Add(fallbackIdentity);
        }

        return new ClaimsPrincipal(clonedIdentities);
    }
}
