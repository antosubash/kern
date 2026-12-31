using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Notes.MinimalApi.Data;

namespace Notes.MinimalApi.Auth;

/// <summary>
/// Keeps cookie tickets in PostgreSQL so sessions survive restarts, are shared across nodes and can be revoked.
/// The cookie carries a random key; only its SHA-256 is stored, so a database leak does not yield live sessions.
/// </summary>
public sealed class PostgresTicketStore(IServiceScopeFactory scopeFactory, TimeProvider clock) : ITicketStore
{
    public Task<string> StoreAsync(AuthenticationTicket ticket) => StoreAsync(ticket, CancellationToken.None);

    public async Task<string> StoreAsync(AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await StoreAsync(ticket, scope.ServiceProvider.GetRequiredService<NotesDbContext>(), cancellationToken);
    }

    public Task<string> StoreAsync(AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken) =>
        StoreAsync(ticket, Db(httpContext), cancellationToken);

    public Task RenewAsync(string key, AuthenticationTicket ticket) => RenewAsync(key, ticket, CancellationToken.None);

    public async Task RenewAsync(string key, AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await RenewAsync(key, ticket, scope.ServiceProvider.GetRequiredService<NotesDbContext>(), cancellationToken);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken) =>
        RenewAsync(key, ticket, Db(httpContext), cancellationToken);

    public Task<AuthenticationTicket?> RetrieveAsync(string key) => RetrieveAsync(key, CancellationToken.None);

    public async Task<AuthenticationTicket?> RetrieveAsync(string key, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await RetrieveAsync(key, scope.ServiceProvider.GetRequiredService<NotesDbContext>(), cancellationToken);
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken) =>
        RetrieveAsync(key, Db(httpContext), cancellationToken);

    public Task RemoveAsync(string key) => RemoveAsync(key, CancellationToken.None);

    public async Task RemoveAsync(string key, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await RemoveAsync(key, scope.ServiceProvider.GetRequiredService<NotesDbContext>(), cancellationToken);
    }

    public Task RemoveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken) =>
        RemoveAsync(key, Db(httpContext), cancellationToken);

    private static NotesDbContext Db(HttpContext httpContext) => httpContext.RequestServices.GetRequiredService<NotesDbContext>();

    private async Task<string> StoreAsync(AuthenticationTicket ticket, NotesDbContext db, CancellationToken cancellationToken)
    {
        var key = Base64UrlKey();
        db.AuthSessions.Add(new AuthSession
        {
            Id = Hash(key),
            Ticket = TicketSerializer.Default.Serialize(ticket),
            ExpiresAt = ExpiresAt(ticket),
        });
        await db.SaveChangesAsync(cancellationToken);
        return key;
    }

    private async Task RenewAsync(string key, AuthenticationTicket ticket, NotesDbContext db, CancellationToken cancellationToken)
    {
        var bytes = TicketSerializer.Default.Serialize(ticket);
        var expiresAt = ExpiresAt(ticket);
        var hash = Hash(key);
        await db.AuthSessions
            .Where(s => s.Id == hash)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Ticket, bytes).SetProperty(s => s.ExpiresAt, expiresAt), cancellationToken);
    }

    private async Task<AuthenticationTicket?> RetrieveAsync(string key, NotesDbContext db, CancellationToken cancellationToken)
    {
        var hash = Hash(key);
        var now = clock.GetUtcNow().UtcDateTime;
        var bytes = await db.AuthSessions
            .AsNoTracking()
            .Where(s => s.Id == hash && s.ExpiresAt > now)
            .Select(s => s.Ticket)
            .FirstOrDefaultAsync(cancellationToken);
        return bytes is null ? null : TicketSerializer.Default.Deserialize(bytes);
    }

    private static async Task RemoveAsync(string key, NotesDbContext db, CancellationToken cancellationToken)
    {
        var hash = Hash(key);
        await db.AuthSessions.Where(s => s.Id == hash).ExecuteDeleteAsync(cancellationToken);
    }

    private DateTime ExpiresAt(AuthenticationTicket ticket) =>
        (ticket.Properties.ExpiresUtc ?? clock.GetUtcNow().AddHours(2)).UtcDateTime;

    internal static string Base64UrlKey() => Microsoft.AspNetCore.WebUtilities.Base64UrlTextEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    internal static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
}

