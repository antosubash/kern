using Kern.Playground.Models;
using Microsoft.AspNetCore.Identity;

namespace Kern.Playground.Services;

public sealed class PlaygroundUserStore : IPlaygroundUserStore
{
    public const string DemoEmail = "demo@kern.dev";

    private readonly PasswordHasher<PlaygroundUserRecord> _passwordHasher = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PlaygroundUserRecord> _usersByEmail;
    private readonly Dictionary<string, PlaygroundUserRecord> _usersById;

    public PlaygroundUserStore()
    {
        string? configuredPassword = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD");
        string seedPassword = string.IsNullOrWhiteSpace(configuredPassword)
            ? "kern-demo-pass"
            : configuredPassword;

        PlaygroundUserRecord demoUser = CreateSeededUser("demo-user", DemoEmail, "Demo User", seedPassword);
        PlaygroundUserRecord adminUser = CreateSeededUser("admin-user", "admin@kern.dev", "Admin User", seedPassword);

        _usersByEmail = new Dictionary<string, PlaygroundUserRecord>(StringComparer.Ordinal)
        {
            [NormalizeEmail(demoUser.Email)] = demoUser,
            [NormalizeEmail(adminUser.Email)] = adminUser,
        };

        _usersById = new Dictionary<string, PlaygroundUserRecord>(StringComparer.Ordinal)
        {
            [demoUser.Id] = demoUser,
            [adminUser.Id] = adminUser,
        };
    }

    public Task<PlaygroundUserRecord?> ValidateCredentialsAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
        {
            return Task.FromResult<PlaygroundUserRecord?>(null);
        }

        PlaygroundUserRecord? user;
        string normalizedEmail = NormalizeEmail(email);
        lock (_gate)
        {
            if (!_usersByEmail.TryGetValue(normalizedEmail, out user))
            {
                return Task.FromResult<PlaygroundUserRecord?>(null);
            }
        }

        PasswordVerificationResult verification = _passwordHasher.VerifyHashedPassword(
            user,
            user.PasswordHash,
            password);

        return verification is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded
            ? Task.FromResult<PlaygroundUserRecord?>(user)
            : Task.FromResult<PlaygroundUserRecord?>(null);
    }

    public Task<PlaygroundUserRecord?> FindByIdAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(userId))
        {
            return Task.FromResult<PlaygroundUserRecord?>(null);
        }

        lock (_gate)
        {
            _usersById.TryGetValue(userId, out PlaygroundUserRecord? user);
            return Task.FromResult(user);
        }
    }

    public Task<PlaygroundUserRecord?> FindByEmailAsync(
        string email,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(email))
        {
            return Task.FromResult<PlaygroundUserRecord?>(null);
        }

        string normalizedEmail = NormalizeEmail(email);
        lock (_gate)
        {
            _usersByEmail.TryGetValue(normalizedEmail, out PlaygroundUserRecord? user);
            return Task.FromResult(user);
        }
    }

    public Task<bool> MarkEmailVerifiedAsync(
        string userId,
        DateTimeOffset verifiedAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(userId))
        {
            return Task.FromResult(false);
        }

        lock (_gate)
        {
            if (!_usersById.TryGetValue(userId, out PlaygroundUserRecord? existing))
            {
                return Task.FromResult(false);
            }

            PlaygroundUserRecord updated = existing with
            {
                EmailVerifiedAt = existing.EmailVerifiedAt ?? verifiedAt.ToUniversalTime(),
            };

            _usersById[updated.Id] = updated;
            _usersByEmail[NormalizeEmail(updated.Email)] = updated;
            return Task.FromResult(true);
        }
    }

    public Task<bool> UpdatePasswordAsync(
        string userId,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(newPassword);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(userId))
        {
            return Task.FromResult(false);
        }

        lock (_gate)
        {
            if (!_usersById.TryGetValue(userId, out PlaygroundUserRecord? existing))
            {
                return Task.FromResult(false);
            }

            string newHash = _passwordHasher.HashPassword(existing, newPassword);
            PlaygroundUserRecord updated = existing with { PasswordHash = newHash };

            _usersById[updated.Id] = updated;
            _usersByEmail[NormalizeEmail(updated.Email)] = updated;
            return Task.FromResult(true);
        }
    }

    private PlaygroundUserRecord CreateSeededUser(string id, string email, string name, string password)
    {
        PlaygroundUserRecord placeholder = new(id, email, name, string.Empty);
        string passwordHash = _passwordHasher.HashPassword(placeholder, password);
        return placeholder with { PasswordHash = passwordHash };
    }

    private static string NormalizeEmail(string email) => email.Trim().ToUpperInvariant();
}
