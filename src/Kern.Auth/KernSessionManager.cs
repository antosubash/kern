using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Kern.Core.Audit;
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
    private readonly IKernAuditLog? _auditLog;

    public KernSessionManager(
        IAuthSessionStore store,
        KernAuthOptions options,
        TimeProvider timeProvider,
        IKernRealtimeRevoker? realtimeRevoker = null,
        IKernAuditLog? auditLog = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _options = options;
        _timeProvider = timeProvider;
        _realtimeRevoker = realtimeRevoker;
        _auditLog = auditLog;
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
        long authTime = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        ClaimsPrincipal stampedPrincipal = StampSessionClaims(principal, sessionId, authTime, additionalAmr: null);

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
        await RecordAuditAsync(
            "auth.session.sign_in",
            actorId: userId,
            resourceType: "session",
            resourceId: sessionId.ToString("D", CultureInfo.InvariantCulture),
            metadata: null,
            cancellationToken);
        return sessionId;
    }

    public async Task SignOutAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        cancellationToken.ThrowIfCancellationRequested();

        string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        string? sessionId = httpContext.User.FindFirstValue(KernAuthDefaults.SessionIdClaimType);

        await httpContext.SignOutAsync(KernAuthDefaults.AuthenticationScheme);

        if (!string.IsNullOrWhiteSpace(sessionId) && _realtimeRevoker is not null)
        {
            await _realtimeRevoker.RevokeSessionAsync(sessionId, cancellationToken);
        }

        RecordAuthAction("sign_out");
        await RecordAuditAsync(
            "auth.session.sign_out",
            actorId: userId,
            resourceType: "session",
            resourceId: sessionId,
            metadata: null,
            cancellationToken);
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
            await RecordAuditAsync(
                "auth.session.revoke",
                actorId: null,
                resourceType: "session",
                resourceId: sessionId.ToString("D", CultureInfo.InvariantCulture),
                metadata: null,
                cancellationToken);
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
            await RecordAuditAsync(
                "auth.session.revoke_all",
                actorId: userId,
                resourceType: "user",
                resourceId: userId,
                metadata: new Dictionary<string, string> { ["count"] = revokedIds.Count.ToString(CultureInfo.InvariantCulture) },
                cancellationToken);
        }

        return revokedIds.Count;
    }

    private Task RecordAuditAsync(
        string action,
        string? actorId,
        string? resourceType,
        string? resourceId,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken) =>
        _auditLog is null
            ? Task.CompletedTask
            : _auditLog.RecordAsync(
                new AuditEventInput
                {
                    Action = action,
                    ActorType = string.IsNullOrEmpty(actorId) ? AuditActorType.System : AuditActorType.User,
                    Outcome = AuditOutcome.Success,
                    ActorId = actorId,
                    ResourceType = resourceType,
                    ResourceId = resourceId,
                    Metadata = metadata,
                },
                cancellationToken);

    public async Task<int> RevokeOtherForUserAsync(
        string userId,
        Guid exceptSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        if (exceptSessionId == Guid.Empty)
        {
            return await RevokeAllForUserAsync(userId, cancellationToken);
        }

        await _store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<Guid> revokedIds = await _store.RevokeOtherForUserAsync(
            userId,
            exceptSessionId,
            cancellationToken);

        if (revokedIds.Count > 0)
        {
            if (_realtimeRevoker is not null)
            {
                foreach (Guid revokedId in revokedIds)
                {
                    await _realtimeRevoker.RevokeSessionAsync(
                        revokedId.ToString("D", CultureInfo.InvariantCulture),
                        cancellationToken);
                }
            }

            RecordAuthAction("revoke_other_sessions");
        }

        return revokedIds.Count;
    }

    public async Task<Guid> ElevateSessionAsync(
        HttpContext httpContext,
        string authenticationMethod,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ValidateAuthenticationMethod(authenticationMethod);
        cancellationToken.ThrowIfCancellationRequested();

        if (httpContext.User.Identity?.IsAuthenticated != true)
        {
            throw new InvalidOperationException("Cannot elevate an unauthenticated session.");
        }

        if (!string.IsNullOrWhiteSpace(httpContext.User.FindFirstValue(KernAuthDefaults.ApiTokenIdClaimType)))
        {
            throw new InvalidOperationException("Cannot elevate an API token principal into an interactive cookie session.");
        }

        string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("Principal must contain a non-empty NameIdentifier claim.");
        }

        string? rawOldSessionId = httpContext.User.FindFirstValue(KernAuthDefaults.SessionIdClaimType);
        Guid oldSessionId = Guid.TryParse(rawOldSessionId, CultureInfo.InvariantCulture, out Guid parsed)
            ? parsed
            : Guid.Empty;

        Guid newSessionId = Guid.CreateVersion7();
        long authTime = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        ClaimsPrincipal elevatedPrincipal = StampSessionClaims(
            httpContext.User,
            newSessionId,
            authTime,
            authenticationMethod);

        AuthenticationProperties properties = new()
        {
            ExpiresUtc = _timeProvider.GetUtcNow().Add(_options.SessionLifetime),
        };

        if (oldSessionId != Guid.Empty)
        {
            await httpContext.SignOutAsync(KernAuthDefaults.AuthenticationScheme);
        }

        // Remove the deletion Set-Cookie header emitted by SignOutAsync before issuing the fresh rotated cookie.
        RemoveCookieHeaderForName(httpContext.Response, _options.CookieName);

        await httpContext.SignInAsync(
            KernAuthDefaults.AuthenticationScheme,
            elevatedPrincipal,
            properties);

        httpContext.User = elevatedPrincipal;

        if (oldSessionId != Guid.Empty)
        {
            // Ensure the old session row is marked revoked even if SignOutAsync saw no cookie key.
            _ = await RevokeSessionAsync(oldSessionId, cancellationToken);
            if (_realtimeRevoker is not null)
            {
                await _realtimeRevoker.RevokeSessionAsync(
                    oldSessionId.ToString("D", CultureInfo.InvariantCulture),
                    cancellationToken);
            }
        }

        RecordAuthAction("step_up");
        return newSessionId;
    }

    public async Task<IReadOnlyList<AuthSessionSummary>> ListActiveSessionsAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        await _store.EnsureSchemaAsync(cancellationToken);
        return await _store.ListActiveAsync(userId, limit, cancellationToken);
    }

    private static void RemoveCookieHeaderForName(HttpResponse response, string cookieName)
    {
        if (!response.Headers.TryGetValue("Set-Cookie", out Microsoft.Extensions.Primitives.StringValues existing))
        {
            return;
        }

        string prefix = $"{cookieName}=";
        List<string> kept = new(existing.Count);
        foreach (string? value in existing)
        {
            if (value is not null && !value.StartsWith(prefix, StringComparison.Ordinal))
            {
                kept.Add(value);
            }
        }

        if (kept.Count == 0)
        {
            _ = response.Headers.Remove("Set-Cookie");
        }
        else
        {
            response.Headers.SetCookie = new Microsoft.Extensions.Primitives.StringValues([.. kept]);
        }
    }

    private static void RecordAuthAction(string action)
    {
        using Activity? activity = KernDiagnostics.AuthSource.StartActivity($"kern.auth.{action}");
        activity?.SetTag("kern.auth.action", action);

        TagList tags = new() { { "kern.auth.action", action } };
        KernDiagnostics.AuthEvents.Add(1, tags);
    }

    private static void ValidateAuthenticationMethod(string method)
    {
        if (string.IsNullOrWhiteSpace(method)
            || method.Length > 32
            || method.Any(static ch => !((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '_' or '-')))
        {
            throw new ArgumentException(
                "Authentication method must be 1-32 lowercase ASCII alphanumeric, '_', or '-' characters.",
                nameof(method));
        }
    }

    internal static ClaimsPrincipal StampSessionId(ClaimsPrincipal principal, Guid sessionId) =>
        StampSessionClaims(principal, sessionId, authTimeUnixSeconds: null, additionalAmr: null);

    internal static ClaimsPrincipal StampSessionClaims(
        ClaimsPrincipal principal,
        Guid sessionId,
        long? authTimeUnixSeconds,
        string? additionalAmr)
    {
        ArgumentNullException.ThrowIfNull(principal);

        ClaimsIdentity? primaryIdentity = principal.Identity as ClaimsIdentity;
        List<ClaimsIdentity> clonedIdentities = [];
        bool stampedPrimary = false;
        bool hasAdditionalAmr = !string.IsNullOrWhiteSpace(additionalAmr)
            && principal.FindAll(KernAuthDefaults.AuthenticationMethodsClaimType)
                .Any(claim => string.Equals(claim.Value, additionalAmr, StringComparison.Ordinal));

        foreach (ClaimsIdentity identity in principal.Identities)
        {
            // Strip any pre-existing session ID (and stale auth_time when re-stamping) across all identities to prevent fixation.
            IEnumerable<Claim> filteredClaims = identity.Claims
                .Where(claim =>
                    !string.Equals(claim.Type, KernAuthDefaults.SessionIdClaimType, StringComparison.Ordinal)
                    && !(authTimeUnixSeconds.HasValue
                        && string.Equals(claim.Type, KernAuthDefaults.AuthenticationTimeClaimType, StringComparison.Ordinal)));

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

                if (authTimeUnixSeconds.HasValue)
                {
                    clone.AddClaim(new Claim(
                        KernAuthDefaults.AuthenticationTimeClaimType,
                        authTimeUnixSeconds.Value.ToString(CultureInfo.InvariantCulture)));
                }

                if (!string.IsNullOrWhiteSpace(additionalAmr) && !hasAdditionalAmr)
                {
                    clone.AddClaim(new Claim(KernAuthDefaults.AuthenticationMethodsClaimType, additionalAmr));
                }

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

            if (authTimeUnixSeconds.HasValue)
            {
                fallbackIdentity.AddClaim(new Claim(
                    KernAuthDefaults.AuthenticationTimeClaimType,
                    authTimeUnixSeconds.Value.ToString(CultureInfo.InvariantCulture)));
            }

            if (!string.IsNullOrWhiteSpace(additionalAmr))
            {
                fallbackIdentity.AddClaim(new Claim(KernAuthDefaults.AuthenticationMethodsClaimType, additionalAmr));
            }

            clonedIdentities.Add(fallbackIdentity);
        }

        return new ClaimsPrincipal(clonedIdentities);
    }
}
