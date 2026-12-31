using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Kern.Inertia;

namespace Kern.Playground.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class LoginRequest
{
    [Required(ErrorMessage = "Email is required.")]
    [EmailAddress(ErrorMessage = "Enter a valid email address.")]
    [StringLength(200)]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Password is required.")]
    [StringLength(200, MinimumLength = 1)]
    public string Password { get; set; } = string.Empty;

    [StringLength(200)]
#pragma warning disable CA1056 // Return URL is validated as a safe local path string by KernRedirectValidator.
    public string? ReturnUrl { get; set; }
#pragma warning restore CA1056
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CreateApiTokenRequest
{
    [Required(ErrorMessage = "Token name is required.")]
    [StringLength(128, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    public IReadOnlyList<string>? Scopes { get; set; }

    [Range(1, 365, ErrorMessage = "ExpiresInDays must be between 1 and 365.")]
    public int? ExpiresInDays { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class VerifyEmailRequest
{
    [Required(ErrorMessage = "Token is required.")]
    [StringLength(256, MinimumLength = 1)]
    public string Token { get; set; } = string.Empty;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ForgotPasswordRequest
{
    [Required(ErrorMessage = "Email is required.")]
    [EmailAddress(ErrorMessage = "Enter a valid email address.")]
    [StringLength(200)]
    public string Email { get; set; } = string.Empty;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ResetPasswordRequest
{
    [Required(ErrorMessage = "Token is required.")]
    [StringLength(256, MinimumLength = 1)]
    public string Token { get; set; } = string.Empty;

    [Required(ErrorMessage = "New password is required.")]
    [StringLength(200, MinimumLength = 8, ErrorMessage = "New password must be between 8 and 200 characters.")]
    public string NewPassword { get; set; } = string.Empty;
}

[KernProps]
public sealed record AuthUserSummary(string Id, string Email, string Name);

[KernProps]
public sealed record AuthCapabilities(bool ManageAccount);

[KernProps]
public sealed record AuthSharedProps(AuthUserSummary? User, AuthCapabilities Can);

[KernProps]
#pragma warning disable CA1054, CA1056 // Return URL is a validated local path string serialized directly for Inertia props.
public sealed record LoginPageProps(string AppName, bool Expired, string? ReturnUrl, string DemoEmail);
#pragma warning restore CA1054, CA1056

[KernProps]
public sealed record AccountSessionItem(
    string SessionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset ExpiresAt,
    bool IsCurrent);

[KernProps]
public sealed record AccountPageProps(
    string AppName,
    AuthUserSummary User,
    string CurrentSessionId,
    string PrivateChannel,
    string RealtimeHubPath,
    IReadOnlyList<AccountSessionItem> Sessions,
    AccountSecuritySummary Security);

public sealed record PlaygroundUserRecord(
    string Id,
    string Email,
    string Name,
    string PasswordHash,
    DateTimeOffset? EmailVerifiedAt = null);
