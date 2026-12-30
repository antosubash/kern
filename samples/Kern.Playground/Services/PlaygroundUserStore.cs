using Kern.Playground.Models;
using Microsoft.AspNetCore.Identity;

namespace Kern.Playground.Services;

public sealed class PlaygroundUserStore : IPlaygroundUserStore
{
    public const string DemoEmail = "demo@kern.dev";

    private readonly PasswordHasher<PlaygroundUserRecord> _passwordHasher = new();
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

        string normalizedEmail = NormalizeEmail(email);
        if (!_usersByEmail.TryGetValue(normalizedEmail, out PlaygroundUserRecord? user))
        {
            return Task.FromResult<PlaygroundUserRecord?>(null);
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

        _usersById.TryGetValue(userId, out PlaygroundUserRecord? user);
        return Task.FromResult(user);
    }

    private PlaygroundUserRecord CreateSeededUser(string id, string email, string name, string password)
    {
        PlaygroundUserRecord placeholder = new(id, email, name, string.Empty);
        string passwordHash = _passwordHasher.HashPassword(placeholder, password);
        return placeholder with { PasswordHash = passwordHash };
    }

    private static string NormalizeEmail(string email) => email.Trim().ToUpperInvariant();
}
