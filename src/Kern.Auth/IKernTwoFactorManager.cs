namespace Kern.Auth;

public interface IKernTwoFactorManager
{
    Task<TotpEnrollmentStart> BeginTotpEnrollmentAsync(
        string userId,
        string accountLabel,
        CancellationToken cancellationToken = default);

    Task<TotpConfirmResult> ConfirmTotpEnrollmentAsync(
        string userId,
        string code,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default);

    Task<TwoFactorVerifyOutcome> VerifyTotpAsync(
        string userId,
        string code,
        CancellationToken cancellationToken = default);

    Task<TwoFactorVerifyOutcome> VerifyRecoveryCodeAsync(
        string userId,
        string recoveryCode,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> RegenerateRecoveryCodesAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<bool> DisableTotpAsync(
        string userId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default);

    Task<TwoFactorStatus> GetStatusAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
