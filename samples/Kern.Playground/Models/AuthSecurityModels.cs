using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Kern.Inertia;

namespace Kern.Playground.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class TotpCodeRequest
{
    [Required(ErrorMessage = "Verification code is required.")]
    [StringLength(16, MinimumLength = 6, ErrorMessage = "Enter a 6-digit verification code.")]
    public string Code { get; set; } = string.Empty;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RecoveryCodeRequest
{
    [Required(ErrorMessage = "Recovery code is required.")]
    [StringLength(64, MinimumLength = 8, ErrorMessage = "Enter a valid recovery code.")]
    public string Code { get; set; } = string.Empty;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class StepUpPasswordRequest
{
    [Required(ErrorMessage = "Password is required.")]
    [StringLength(200, MinimumLength = 1)]
    public string Password { get; set; } = string.Empty;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PasskeyRegisterCompleteRequest
{
    [Required(ErrorMessage = "Challenge handle is required.")]
    [StringLength(256, MinimumLength = 1)]
    public string ChallengeHandle { get; set; } = string.Empty;

    [Required(ErrorMessage = "Credential JSON is required.")]
    [StringLength(65536, MinimumLength = 2)]
    public string CredentialJson { get; set; } = string.Empty;

    [StringLength(128)]
    public string? Name { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PasskeyAssertOptionsRequest
{
    [StringLength(200)]
    public string? Email { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PasskeyAssertCompleteRequest
{
    [Required(ErrorMessage = "Challenge handle is required.")]
    [StringLength(256, MinimumLength = 1)]
    public string ChallengeHandle { get; set; } = string.Empty;

    [Required(ErrorMessage = "Credential JSON is required.")]
    [StringLength(65536, MinimumLength = 2)]
    public string CredentialJson { get; set; } = string.Empty;
}

[KernProps]
public sealed record AccountPasskeyItem(
    string CredentialId,
    string? Name,
    uint SignCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt);

[KernProps]
public sealed record AccountSecuritySummary(
    bool TotpEnabled,
    int RemainingRecoveryCodes,
    DateTimeOffset? TotpConfirmedAt,
    bool StepUpFresh,
    IReadOnlyList<AccountPasskeyItem> Passkeys);
