using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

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

    public async Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        await _store.EnsureSchemaAsync();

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
        await _store.CreateAsync(sessionId, HashSessionKey(sessionKey), userId, ticketBytes, expiresAt);

        return sessionKey;
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        AuthSessionRecord? record = await _store.GetActiveByKeyHashAsync(HashSessionKey(key));
        if (record is null)
        {
            return null;
        }

        return TicketSerializer.Default.Deserialize(record.TicketBytes);
    }

    public async Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        DateTimeOffset expiresAt = ticket.Properties.ExpiresUtc
            ?? _timeProvider.GetUtcNow().Add(_options.SessionLifetime);

        byte[] ticketBytes = TicketSerializer.Default.Serialize(ticket);
        await _store.RenewByKeyHashAsync(HashSessionKey(key), ticketBytes, expiresAt);
    }

    public async Task RemoveAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        await _store.RevokeByKeyHashAsync(HashSessionKey(key));
    }

    internal static string HashSessionKey(string sessionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionKey));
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
