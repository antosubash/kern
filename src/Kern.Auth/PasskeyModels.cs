using Microsoft.AspNetCore.Identity;

namespace Kern.Auth;

public static class PasskeyChallengePurposes
{
    public const string Attestation = "attestation";
    public const string Assertion = "assertion";

    public static bool IsValid(string? purpose) =>
        string.Equals(purpose, Attestation, StringComparison.Ordinal)
        || string.Equals(purpose, Assertion, StringComparison.Ordinal);
}

public sealed record KernPasskeyUser(string Id, string UserName, string DisplayName);

public sealed record StoredPasskey(string UserId, UserPasskeyInfo Info, DateTimeOffset? LastUsedAt = null)
{
    // Redact raw public key, attestation object, and client data JSON from logs/traces (Rule 14).
    public override string ToString() =>
        $"StoredPasskey {{ UserId = [REDACTED], SignCount = {Info.SignCount}, IsUserVerified = {Info.IsUserVerified}, CreatedAt = {Info.CreatedAt} }}";
}

public sealed record PasskeySummary(
    ReadOnlyMemory<byte> CredentialId,
    string CredentialIdEncoded,
    string? Name,
    uint SignCount,
    IReadOnlyList<string> Transports,
    bool IsUserVerified,
    bool IsBackupEligible,
    bool IsBackedUp,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt)
{
    public override string ToString() =>
        $"PasskeySummary {{ Name = {Name ?? "(unnamed)"}, SignCount = {SignCount}, IsUserVerified = {IsUserVerified}, CreatedAt = {CreatedAt} }}";
}

public sealed record PasskeyChallengeRecord(
    Guid ChallengeId,
    string Purpose,
    string? UserId,
    string StateJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConsumedAt)
{
    // Redact serialized WebAuthn challenge state from logs and traces (Rule 14).
    public override string ToString() =>
        $"PasskeyChallengeRecord {{ ChallengeId = {ChallengeId:D}, Purpose = {Purpose}, ExpiresAt = {ExpiresAt}, ConsumedAt = {ConsumedAt} }}";
}

public sealed record PasskeyOptionsResult(
    string ChallengeHandle,
    string OptionsJson,
    DateTimeOffset ExpiresAt)
{
    // Redact challenge handle and WebAuthn challenge payload from logs and traces (Rule 14).
    public override string ToString() =>
        $"PasskeyOptionsResult {{ ChallengeHandle = [REDACTED], OptionsJson = [REDACTED], ExpiresAt = {ExpiresAt} }}";
}

public sealed record PasskeyRegistrationOutcome(
    bool Succeeded,
    PasskeySummary? Passkey,
    string? Error)
{
    public static PasskeyRegistrationOutcome Success(PasskeySummary passkey) =>
        new(true, passkey, null);

    public static PasskeyRegistrationOutcome Failed(string error) =>
        new(false, null, error);
}

public sealed record PasskeyAssertionOutcome(
    bool Succeeded,
    string? UserId,
    string? CredentialIdEncoded,
    string? Error)
{
    public static PasskeyAssertionOutcome Success(string userId, string credentialIdEncoded) =>
        new(true, userId, credentialIdEncoded, null);

    public static PasskeyAssertionOutcome Failed(string error) =>
        new(false, null, null, error);
}
