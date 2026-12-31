namespace Kern.Auth;

public sealed record TotpRecord(
    string UserId,
    string ProtectedSecret,
    bool IsEnabled,
    long? LastUsedTimeStep,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset UpdatedAt)
{
    // Redact encrypted secret material from logs, debugger views, and error traces (Rule 14).
    public override string ToString() =>
        $"TotpRecord {{ UserId = [REDACTED], IsEnabled = {IsEnabled}, LastUsedTimeStep = {LastUsedTimeStep}, ConfirmedAt = {ConfirmedAt} }}";
}

public sealed record TotpEnrollmentStart(string SharedSecretBase32, Uri ProvisioningUri)
{
    // Redact TOTP secret and provisioning URI from all string representations (Rule 14).
    public override string ToString() =>
        "TotpEnrollmentStart { SharedSecretBase32 = [REDACTED], ProvisioningUri = [REDACTED] }";
}

public sealed record TotpConfirmResult(
    bool Succeeded,
    IReadOnlyList<string> RecoveryCodes,
    string? Error)
{
    public static TotpConfirmResult Success(IReadOnlyList<string> recoveryCodes) =>
        new(true, recoveryCodes, null);

    public static TotpConfirmResult Failed(string error) =>
        new(false, [], error);

    // Redact one-time recovery codes from all string representations (Rule 14).
    public override string ToString() =>
        $"TotpConfirmResult {{ Succeeded = {Succeeded}, RecoveryCodeCount = {RecoveryCodes.Count}, Error = {Error} }}";
}

public sealed record TwoFactorStatus(
    bool TotpEnabled,
    int RemainingRecoveryCodes,
    DateTimeOffset? ConfirmedAt);

public sealed record TwoFactorVerifyOutcome(bool Succeeded, string? Method, string? Error)
{
    public static TwoFactorVerifyOutcome Success(string method) =>
        new(true, method, null);

    public static TwoFactorVerifyOutcome Failed(string error) =>
        new(false, null, error);
}
