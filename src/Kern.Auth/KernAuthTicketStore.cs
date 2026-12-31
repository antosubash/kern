using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;

namespace Kern.Auth;

public sealed class KernAuthTicketStore : ITicketStore
{
    private const int _sessionKeyHexLength = 64;

    private readonly IAuthSessionStore _store;
    private readonly KernAuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public KernAuthTicketStore(
        IAuthSessionStore store,
        KernAuthOptions options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _options = options;
        _timeProvider = timeProvider;
    }

    public Task<string> StoreAsync(AuthenticationTicket ticket) =>
        StoreAsync(ticket, CancellationToken.None);

    public Task<string> StoreAsync(AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken) =>
        StoreAsync(ticket, cancellationToken);

    public async Task<string> StoreAsync(AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        await _store.EnsureSchemaAsync(cancellationToken);

        string? userId = ticket.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException(
                "Authentication ticket principal must contain a non-empty NameIdentifier claim.");
        }

        AuthenticationTicket ticketToPersist = EnsureSessionId(ticket, out Guid sessionId);
        string sessionKey = RandomNumberGenerator.GetHexString(_sessionKeyHexLength, lowercase: true);
        DateTimeOffset expiresAt = ticketToPersist.Properties.ExpiresUtc
            ?? _timeProvider.GetUtcNow().Add(_options.SessionLifetime);

        byte[] ticketBytes = TicketSerializer.Default.Serialize(ticketToPersist);
        await _store.CreateAsync(sessionId, HashSessionKey(sessionKey), userId, ticketBytes, expiresAt, cancellationToken);

        return sessionKey;
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key) =>
        RetrieveAsync(key, CancellationToken.None);

    public Task<AuthenticationTicket?> RetrieveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken) =>
        RetrieveAsync(key, cancellationToken);

    public async Task<AuthenticationTicket?> RetrieveAsync(string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        AuthSessionRecord? record = await _store.GetActiveByKeyHashAsync(HashSessionKey(key), cancellationToken);
        if (record is null)
        {
            return null;
        }

        return TicketSerializer.Default.Deserialize(record.TicketBytes);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket) =>
        RenewAsync(key, ticket, CancellationToken.None);

    public Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken) =>
        RenewAsync(key, ticket, cancellationToken);

    public async Task RenewAsync(string key, AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        DateTimeOffset expiresAt = ticket.Properties.ExpiresUtc
            ?? _timeProvider.GetUtcNow().Add(_options.SessionLifetime);

        byte[] ticketBytes = TicketSerializer.Default.Serialize(ticket);
        await _store.RenewByKeyHashAsync(HashSessionKey(key), ticketBytes, expiresAt, cancellationToken);
    }

    public Task RemoveAsync(string key) =>
        RemoveAsync(key, CancellationToken.None);

    public Task RemoveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken) =>
        RemoveAsync(key, cancellationToken);

    public async Task RemoveAsync(string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        await _store.RevokeByKeyHashAsync(HashSessionKey(key), cancellationToken);
    }

    internal static string HashSessionKey(string sessionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        if (sessionKey.Length <= 128)
        {
            Span<byte> utf8 = stackalloc byte[Encoding.UTF8.GetMaxByteCount(sessionKey.Length)];
            int written = Encoding.UTF8.GetBytes(sessionKey.AsSpan(), utf8);
            SHA256.HashData(utf8[..written], hash);
            return Convert.ToHexStringLower(hash);
        }

        SHA256.HashData(Encoding.UTF8.GetBytes(sessionKey), hash);
        return Convert.ToHexStringLower(hash);
    }

    private static AuthenticationTicket EnsureSessionId(AuthenticationTicket ticket, out Guid sessionId)
    {
        string? rawSessionId = ticket.Principal.FindFirstValue(KernAuthDefaults.SessionIdClaimType);
        if (Guid.TryParse(rawSessionId, CultureInfo.InvariantCulture, out Guid parsed) && parsed != Guid.Empty)
        {
            sessionId = parsed;
            return ticket;
        }

        sessionId = Guid.CreateVersion7();

        // Clone without mutating the caller's principal so persisted ticket claims match the store row.
        ClaimsPrincipal clonedPrincipal = KernSessionManager.StampSessionId(ticket.Principal, sessionId);
        return new AuthenticationTicket(clonedPrincipal, ticket.Properties, ticket.AuthenticationScheme);
    }
}
