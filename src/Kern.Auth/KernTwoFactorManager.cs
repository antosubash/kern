using System.Diagnostics;
using System.Security.Cryptography;
using Kern.Core.Diagnostics;
using Microsoft.AspNetCore.DataProtection;

namespace Kern.Auth;

public sealed class KernTwoFactorManager : IKernTwoFactorManager
{
    private const string _protectorPurpose = "Kern.Auth.TotpSecret.v1";
    private const string _invalidCodeMessage = "Invalid verification code.";
    private const string _invalidRecoveryCodeMessage = "Invalid or already used recovery code.";
    private const string _notEnrolledMessage = "Two-factor authentication is not enabled for this account.";

    private readonly ITwoFactorStore _store;
    private readonly IKernSessionManager _sessionManager;
    private readonly IDataProtector _secretProtector;
    private readonly KernAuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public KernTwoFactorManager(
        ITwoFactorStore store,
        IKernSessionManager sessionManager,
        IDataProtectionProvider dataProtectionProvider,
        KernAuthOptions options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _sessionManager = sessionManager;
        _secretProtector = dataProtectionProvider.CreateProtector(_protectorPurpose);
        _options = options;
        _timeProvider = timeProvider;
    }

    public async Task<TotpEnrollmentStart> BeginTotpEnrollmentAsync(
        string userId,
        string accountLabel,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountLabel);

        await _store.EnsureSchemaAsync(cancellationToken);

        TotpRecord? existing = await _store.GetTotpAsync(userId, cancellationToken);
        if (existing is { IsEnabled: true })
        {
            throw new InvalidOperationException("Two-factor authentication is already enabled for this user.");
        }

        byte[] secretBytes = TotpCrypto.GenerateSecret(TotpCrypto.DefaultSecretByteLength);
        string base32Secret = TotpCrypto.EncodeBase32(secretBytes);
        Uri provisioningUri = TotpCrypto.BuildProvisioningUri(
            _options.TotpIssuer,
            accountLabel,
            secretBytes,
            KernAuthDefaults.DefaultTotpDigits,
            KernAuthDefaults.DefaultTotpPeriodSeconds);

        string protectedSecret = _secretProtector.Protect(Convert.ToBase64String(secretBytes));
        CryptographicOperations.ZeroMemory(secretBytes);

        await _store.UpsertPendingTotpAsync(userId, protectedSecret, cancellationToken);

        RecordAuthAction("totp_enrollment_started");
        return new TotpEnrollmentStart(base32Secret, provisioningUri);
    }

    public async Task<TotpConfirmResult> ConfirmTotpEnrollmentAsync(
        string userId,
        string code,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        await _store.EnsureSchemaAsync(cancellationToken);

        TotpRecord? record = await _store.GetTotpAsync(userId, cancellationToken);
        if (record is null)
        {
            RecordAuthAction("totp_confirm_failed");
            return TotpConfirmResult.Failed("No pending two-factor enrollment found.");
        }

        if (record.IsEnabled)
        {
            RecordAuthAction("totp_confirm_failed");
            return TotpConfirmResult.Failed("Two-factor authentication is already enabled.");
        }

        byte[]? secretBytes = UnprotectSecret(record.ProtectedSecret);
        if (secretBytes is null)
        {
            RecordAuthAction("totp_confirm_failed");
            return TotpConfirmResult.Failed(_invalidCodeMessage);
        }

        bool matched;
        long matchedStep;
        try
        {
            matched = TotpCrypto.TryFindMatchingTimeStep(
                secretBytes,
                code,
                _timeProvider.GetUtcNow(),
                _options.TotpAllowedDriftSteps,
                out matchedStep);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        if (!matched)
        {
            RecordAuthAction("totp_confirm_failed");
            return TotpConfirmResult.Failed(_invalidCodeMessage);
        }

        IReadOnlyList<string> plaintextCodes = TotpCrypto.GenerateRecoveryCodes(_options.RecoveryCodeCount);
        string[] hashes = plaintextCodes.Select(TotpCrypto.HashNormalizedRecoveryCode).ToArray();

        bool enabled = await _store.EnableTotpAsync(userId, matchedStep, hashes, cancellationToken);
        if (!enabled)
        {
            RecordAuthAction("totp_confirm_failed");
            return TotpConfirmResult.Failed("Two-factor enrollment could not be completed.");
        }

        // Rule 15: enrolling a new strong factor revokes all other active sessions & SignalR connections.
        await RevokeOtherSessionsAsync(userId, currentSessionId, cancellationToken);

        RecordAuthAction("totp_enabled");
        return TotpConfirmResult.Success(plaintextCodes);
    }

    public async Task<TwoFactorVerifyOutcome> VerifyTotpAsync(
        string userId,
        string code,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        await _store.EnsureSchemaAsync(cancellationToken);

        TotpRecord? record = await _store.GetTotpAsync(userId, cancellationToken);
        if (record is not { IsEnabled: true })
        {
            RecordAuthAction("totp_verify_failed");
            return TwoFactorVerifyOutcome.Failed(_invalidCodeMessage);
        }

        byte[]? secretBytes = UnprotectSecret(record.ProtectedSecret);
        if (secretBytes is null)
        {
            RecordAuthAction("totp_verify_failed");
            return TwoFactorVerifyOutcome.Failed(_invalidCodeMessage);
        }

        bool matched;
        long matchedStep;
        try
        {
            matched = TotpCrypto.TryFindMatchingTimeStep(
                secretBytes,
                code,
                _timeProvider.GetUtcNow(),
                _options.TotpAllowedDriftSteps,
                out matchedStep);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        if (!matched)
        {
            RecordAuthAction("totp_verify_failed");
            return TwoFactorVerifyOutcome.Failed(_invalidCodeMessage);
        }

        // Enforce strict replay prevention atomically in the backing store across all nodes.
        bool recorded = await _store.TryRecordTotpTimeStepAsync(userId, matchedStep, cancellationToken);
        if (!recorded)
        {
            RecordAuthAction("totp_replay_rejected");
            return TwoFactorVerifyOutcome.Failed(_invalidCodeMessage);
        }

        RecordAuthAction("totp_verified");
        return TwoFactorVerifyOutcome.Success("totp");
    }

    public async Task<TwoFactorVerifyOutcome> VerifyRecoveryCodeAsync(
        string userId,
        string recoveryCode,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);

        if (!TotpCrypto.TryHashRecoveryCode(recoveryCode, out string codeHash))
        {
            RecordAuthAction("recovery_verify_failed");
            return TwoFactorVerifyOutcome.Failed(_invalidRecoveryCodeMessage);
        }

        await _store.EnsureSchemaAsync(cancellationToken);

        TotpRecord? record = await _store.GetTotpAsync(userId, cancellationToken);
        if (record is not { IsEnabled: true })
        {
            RecordAuthAction("recovery_verify_failed");
            return TwoFactorVerifyOutcome.Failed(_invalidRecoveryCodeMessage);
        }

        bool consumed = await _store.ConsumeRecoveryCodeAsync(userId, codeHash, cancellationToken);
        if (!consumed)
        {
            RecordAuthAction("recovery_verify_failed");
            return TwoFactorVerifyOutcome.Failed(_invalidRecoveryCodeMessage);
        }

        RecordAuthAction("recovery_verified");
        return TwoFactorVerifyOutcome.Success("recovery");
    }

    public async Task<IReadOnlyList<string>> RegenerateRecoveryCodesAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        await _store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<string> plaintextCodes = TotpCrypto.GenerateRecoveryCodes(_options.RecoveryCodeCount);
        string[] hashes = plaintextCodes.Select(TotpCrypto.HashNormalizedRecoveryCode).ToArray();

        bool replaced = await _store.ReplaceRecoveryCodesAsync(userId, hashes, cancellationToken);
        if (!replaced)
        {
            throw new InvalidOperationException(_notEnrolledMessage);
        }

        RecordAuthAction("recovery_codes_regenerated");
        return plaintextCodes;
    }

    public async Task<bool> DisableTotpAsync(
        string userId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        await _store.EnsureSchemaAsync(cancellationToken);

        bool disabled = await _store.DisableTotpAsync(userId, cancellationToken);
        if (disabled)
        {
            // Rule 15: removing a factor revokes all other active sessions & SignalR connections.
            await RevokeOtherSessionsAsync(userId, currentSessionId, cancellationToken);
            RecordAuthAction("totp_disabled");
        }

        return disabled;
    }

    public async Task<TwoFactorStatus> GetStatusAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        await _store.EnsureSchemaAsync(cancellationToken);

        TotpRecord? record = await _store.GetTotpAsync(userId, cancellationToken);
        if (record is not { IsEnabled: true })
        {
            return new TwoFactorStatus(TotpEnabled: false, RemainingRecoveryCodes: 0, ConfirmedAt: null);
        }

        int remaining = await _store.CountRemainingRecoveryCodesAsync(userId, cancellationToken);
        return new TwoFactorStatus(TotpEnabled: true, RemainingRecoveryCodes: remaining, ConfirmedAt: record.ConfirmedAt);
    }

    private Task<int> RevokeOtherSessionsAsync(
        string userId,
        Guid? currentSessionId,
        CancellationToken cancellationToken) =>
        currentSessionId.HasValue && currentSessionId.Value != Guid.Empty
            ? _sessionManager.RevokeOtherForUserAsync(userId, currentSessionId.Value, cancellationToken)
            : _sessionManager.RevokeAllForUserAsync(userId, cancellationToken);

    private byte[]? UnprotectSecret(string protectedSecret)
    {
        try
        {
            string base64 = _secretProtector.Unprotect(protectedSecret);
            return Convert.FromBase64String(base64);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static void RecordAuthAction(string action)
    {
        using Activity? activity = KernDiagnostics.AuthSource.StartActivity($"kern.auth.{action}");
        activity?.SetTag("kern.auth.action", action);

        TagList tags = new() { { "kern.auth.action", action } };
        KernDiagnostics.AuthEvents.Add(1, tags);
    }
}
