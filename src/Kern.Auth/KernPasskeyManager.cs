using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using Kern.Core.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kern.Auth;

public sealed class KernPasskeyManager : IKernPasskeyManager, IDisposable
{
    private const int _challengeHandleHexLength = 64;
    private const int _maxCredentialJsonLength = 65_536;
    private const int _maxPasskeyNameLength = 128;
    private const string _invalidChallengeMessage = "Invalid or expired passkey challenge.";
    private const string _invalidCredentialMessage = "Passkey verification failed.";

    private readonly IPasskeyStore _passkeyStore;
    private readonly IPasskeyChallengeStore _challengeStore;
    private readonly IKernSessionManager _sessionManager;
    private readonly KernIdentityPasskeyStore _identityStore;
    private readonly UserManager<KernPasskeyUser> _userManager;
    private readonly PasskeyHandler<KernPasskeyUser> _passkeyHandler;
    private readonly KernAuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public KernPasskeyManager(
        IPasskeyStore passkeyStore,
        IPasskeyChallengeStore challengeStore,
        IKernSessionManager sessionManager,
        KernAuthOptions options,
        TimeProvider timeProvider,
        IServiceProvider serviceProvider,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(passkeyStore);
        ArgumentNullException.ThrowIfNull(challengeStore);
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        _passkeyStore = passkeyStore;
        _challengeStore = challengeStore;
        _sessionManager = sessionManager;
        _options = options;
        _timeProvider = timeProvider;

        _identityStore = new KernIdentityPasskeyStore(passkeyStore);
        _userManager = new UserManager<KernPasskeyUser>(
            _identityStore,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<KernPasskeyUser>(),
            [],
            [],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            serviceProvider,
            loggerFactory.CreateLogger<UserManager<KernPasskeyUser>>());

        IdentityPasskeyOptions passkeyOptions = new()
        {
            AuthenticatorTimeout = options.PasskeyChallengeLifetime,
            ServerDomain = options.PasskeyServerDomain,
        };
        options.ConfigurePasskeys?.Invoke(passkeyOptions);

        _passkeyHandler = new PasskeyHandler<KernPasskeyUser>(
            _userManager,
            Options.Create(passkeyOptions));
    }

    public async Task<PasskeyOptionsResult> BeginRegistrationAsync(
        HttpContext httpContext,
        string userId,
        string userName,
        string displayName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        await _passkeyStore.EnsureSchemaAsync(cancellationToken);
        await _challengeStore.EnsureSchemaAsync(cancellationToken);

        PasskeyUserEntity userEntity = new()
        {
            Id = userId,
            Name = userName,
            DisplayName = displayName,
        };

        PasskeyCreationOptionsResult created = await _passkeyHandler.MakeCreationOptionsAsync(
            userEntity,
            httpContext);

        string attestationState = string.IsNullOrWhiteSpace(created.AttestationState)
            ? throw new InvalidOperationException("Passkey handler returned an empty attestation state.")
            : created.AttestationState;

        PasskeyOptionsResult result = await PersistChallengeAsync(
            PasskeyChallengePurposes.Attestation,
            userId,
            attestationState,
            created.CreationOptionsJson,
            cancellationToken);

        RecordAuthAction("passkey_registration_started");
        return result;
    }

    public async Task<PasskeyRegistrationOutcome> CompleteRegistrationAsync(
        HttpContext httpContext,
        string userId,
        string challengeHandle,
        string credentialJson,
        string? passkeyName = null,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        KernApiTokenManager.ValidateUserId(userId);

        if (!IsValidCredentialJson(credentialJson))
        {
            RecordAuthAction("passkey_registration_failed");
            return PasskeyRegistrationOutcome.Failed("Credential payload is missing or exceeds allowed size.");
        }

        string? validatedName = ValidatePasskeyName(passkeyName, out string? nameError);
        if (nameError is not null)
        {
            RecordAuthAction("passkey_registration_failed");
            return PasskeyRegistrationOutcome.Failed(nameError);
        }

        if (!KernAuthTokenManager.IsWellFormedPlaintextToken(challengeHandle, KernAuthDefaults.PasskeyChallengePrefix))
        {
            RecordAuthAction("passkey_registration_failed");
            return PasskeyRegistrationOutcome.Failed(_invalidChallengeMessage);
        }

        await _passkeyStore.EnsureSchemaAsync(cancellationToken);
        await _challengeStore.EnsureSchemaAsync(cancellationToken);

        string challengeHash = KernApiTokenManager.HashToken(challengeHandle);
        PasskeyChallengeRecord? challenge = await _challengeStore.ConsumeAsync(
            challengeHash,
            PasskeyChallengePurposes.Attestation,
            expectedUserId: userId,
            cancellationToken);

        if (challenge is null)
        {
            RecordAuthAction("passkey_registration_failed");
            return PasskeyRegistrationOutcome.Failed(_invalidChallengeMessage);
        }

        PasskeyAttestationResult attestation = await _passkeyHandler.PerformAttestationAsync(
            new PasskeyAttestationContext
            {
                HttpContext = httpContext,
                CredentialJson = credentialJson,
                AttestationState = challenge.StateJson,
            });

        if (!attestation.Succeeded || attestation.Passkey is null)
        {
            RecordAuthAction("passkey_registration_failed");
            return PasskeyRegistrationOutcome.Failed(_invalidCredentialMessage);
        }

        if (attestation.UserEntity is null
            || !string.Equals(attestation.UserEntity.Id, userId, StringComparison.Ordinal))
        {
            RecordAuthAction("passkey_registration_failed");
            return PasskeyRegistrationOutcome.Failed(_invalidChallengeMessage);
        }

        UserPasskeyInfo passkey = attestation.Passkey;
        if (!string.IsNullOrEmpty(validatedName))
        {
            passkey.Name = validatedName;
        }

        StoredPasskey? existing = await _passkeyStore.FindByCredentialIdAsync(passkey.CredentialId, cancellationToken);
        if (existing is not null && !string.Equals(existing.UserId, userId, StringComparison.Ordinal))
        {
            RecordAuthAction("passkey_registration_failed");
            return PasskeyRegistrationOutcome.Failed("This passkey credential is already registered.");
        }

        await _passkeyStore.AddOrUpdateAsync(userId, passkey, cancellationToken);

        // Rule 15: enrolling a new passkey revokes all other active sessions & SignalR connections.
        await RevokeOtherSessionsAsync(userId, currentSessionId, cancellationToken);

        RecordAuthAction("passkey_registered");
        return PasskeyRegistrationOutcome.Success(ToSummary(passkey, lastUsedAt: null));
    }

    public async Task<PasskeyOptionsResult> BeginAssertionAsync(
        HttpContext httpContext,
        string? userId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (userId is not null)
        {
            KernApiTokenManager.ValidateUserId(userId);
        }

        await _passkeyStore.EnsureSchemaAsync(cancellationToken);
        await _challengeStore.EnsureSchemaAsync(cancellationToken);

        KernPasskeyUser? user = userId is null ? null : new KernPasskeyUser(userId, userId, userId);
        PasskeyRequestOptionsResult requested = await _passkeyHandler.MakeRequestOptionsAsync(
            user,
            httpContext);

        string assertionState = string.IsNullOrWhiteSpace(requested.AssertionState)
            ? throw new InvalidOperationException("Passkey handler returned an empty assertion state.")
            : requested.AssertionState;

        PasskeyOptionsResult result = await PersistChallengeAsync(
            PasskeyChallengePurposes.Assertion,
            userId,
            assertionState,
            requested.RequestOptionsJson,
            cancellationToken);

        RecordAuthAction("passkey_assertion_started");
        return result;
    }

    public async Task<PasskeyAssertionOutcome> CompleteAssertionAsync(
        HttpContext httpContext,
        string challengeHandle,
        string credentialJson,
        string? expectedUserId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (expectedUserId is not null)
        {
            KernApiTokenManager.ValidateUserId(expectedUserId);
        }

        if (!IsValidCredentialJson(credentialJson))
        {
            RecordAuthAction("passkey_assertion_failed");
            return PasskeyAssertionOutcome.Failed("Credential payload is missing or exceeds allowed size.");
        }

        if (!KernAuthTokenManager.IsWellFormedPlaintextToken(challengeHandle, KernAuthDefaults.PasskeyChallengePrefix))
        {
            RecordAuthAction("passkey_assertion_failed");
            return PasskeyAssertionOutcome.Failed(_invalidChallengeMessage);
        }

        await _passkeyStore.EnsureSchemaAsync(cancellationToken);
        await _challengeStore.EnsureSchemaAsync(cancellationToken);

        string challengeHash = KernApiTokenManager.HashToken(challengeHandle);
        PasskeyChallengeRecord? challenge = await _challengeStore.ConsumeAsync(
            challengeHash,
            PasskeyChallengePurposes.Assertion,
            expectedUserId,
            cancellationToken);

        if (challenge is null)
        {
            RecordAuthAction("passkey_assertion_failed");
            return PasskeyAssertionOutcome.Failed(_invalidChallengeMessage);
        }

        PasskeyAssertionResult<KernPasskeyUser> assertion = await _passkeyHandler.PerformAssertionAsync(
            new PasskeyAssertionContext
            {
                HttpContext = httpContext,
                CredentialJson = credentialJson,
                AssertionState = challenge.StateJson,
            });

        if (!assertion.Succeeded || assertion.User is null || assertion.Passkey is null)
        {
            RecordAuthAction("passkey_assertion_failed");
            return PasskeyAssertionOutcome.Failed(_invalidCredentialMessage);
        }

        string assertedUserId = assertion.User.Id;
        if (expectedUserId is not null && !string.Equals(assertedUserId, expectedUserId, StringComparison.Ordinal))
        {
            RecordAuthAction("passkey_assertion_failed");
            return PasskeyAssertionOutcome.Failed(_invalidCredentialMessage);
        }

        if (challenge.UserId is not null && !string.Equals(assertedUserId, challenge.UserId, StringComparison.Ordinal))
        {
            RecordAuthAction("passkey_assertion_failed");
            return PasskeyAssertionOutcome.Failed(_invalidCredentialMessage);
        }

        bool counterUpdated = await _passkeyStore.TryUpdateSignCountAsync(
            assertedUserId,
            assertion.Passkey.CredentialId,
            assertion.Passkey.SignCount,
            cancellationToken);

        if (!counterUpdated)
        {
            RecordAuthAction("passkey_signcount_rejected");
            return PasskeyAssertionOutcome.Failed(_invalidCredentialMessage);
        }

        RecordAuthAction("passkey_asserted");
        return PasskeyAssertionOutcome.Success(
            assertedUserId,
            Base64Url.EncodeToString(assertion.Passkey.CredentialId));
    }

    public async Task<IReadOnlyList<PasskeySummary>> ListAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        await _passkeyStore.EnsureSchemaAsync(cancellationToken);
        return await _passkeyStore.ListSummariesAsync(userId, cancellationToken);
    }

    public async Task<bool> RemoveAsync(
        string userId,
        byte[] credentialId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        ValidateCredentialId(credentialId);
        await _passkeyStore.EnsureSchemaAsync(cancellationToken);

        bool removed = await _passkeyStore.RemoveAsync(userId, credentialId, cancellationToken);
        if (removed)
        {
            // Rule 15: removing a passkey revokes all other active sessions & SignalR connections.
            await RevokeOtherSessionsAsync(userId, currentSessionId, cancellationToken);
            RecordAuthAction("passkey_removed");
        }

        return removed;
    }

    internal static void ValidateCredentialId(byte[] credentialId)
    {
        ArgumentNullException.ThrowIfNull(credentialId);
        if (credentialId.Length is 0 or > 1024)
        {
            throw new ArgumentException("Credential ID must be between 1 and 1024 bytes.", nameof(credentialId));
        }
    }

    internal static void ValidatePurpose(string purpose)
    {
        if (!PasskeyChallengePurposes.IsValid(purpose))
        {
            throw new ArgumentException(
                $"Unsupported passkey challenge purpose. Expected '{PasskeyChallengePurposes.Attestation}' or '{PasskeyChallengePurposes.Assertion}'.",
                nameof(purpose));
        }
    }

    internal static PasskeySummary ToSummary(UserPasskeyInfo info, DateTimeOffset? lastUsedAt) =>
        new(
            info.CredentialId.ToArray(),
            Base64Url.EncodeToString(info.CredentialId),
            info.Name,
            info.SignCount,
            info.Transports is null ? [] : [.. info.Transports],
            info.IsUserVerified,
            info.IsBackupEligible,
            info.IsBackedUp,
            info.CreatedAt,
            lastUsedAt);

    private async Task<PasskeyOptionsResult> PersistChallengeAsync(
        string purpose,
        string? userId,
        string stateJson,
        string optionsJson,
        CancellationToken cancellationToken)
    {
        Guid challengeId = Guid.CreateVersion7();
        string challengeHandle = $"{KernAuthDefaults.PasskeyChallengePrefix}{RandomNumberGenerator.GetHexString(_challengeHandleHexLength, lowercase: true)}";
        string challengeHash = KernApiTokenManager.HashToken(challengeHandle);
        DateTimeOffset expiresAt = _timeProvider.GetUtcNow().Add(_options.PasskeyChallengeLifetime);

        await _challengeStore.CreateAsync(
            challengeId,
            challengeHash,
            purpose,
            userId,
            stateJson,
            expiresAt,
            cancellationToken);

        return new PasskeyOptionsResult(challengeHandle, optionsJson, expiresAt);
    }

    private Task<int> RevokeOtherSessionsAsync(
        string userId,
        Guid? currentSessionId,
        CancellationToken cancellationToken) =>
        currentSessionId.HasValue && currentSessionId.Value != Guid.Empty
            ? _sessionManager.RevokeOtherForUserAsync(userId, currentSessionId.Value, cancellationToken)
            : _sessionManager.RevokeAllForUserAsync(userId, cancellationToken);

    private static bool IsValidCredentialJson(string? json) =>
        !string.IsNullOrWhiteSpace(json) && json.Length <= _maxCredentialJsonLength;

    private static string? ValidatePasskeyName(string? name, out string? error)
    {
        error = null;
        if (name is null)
        {
            return null;
        }

        string trimmed = name.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed.Length > _maxPasskeyNameLength || trimmed.Any(char.IsControl))
        {
            error = $"Passkey name must be at most {_maxPasskeyNameLength} characters without control characters.";
            return null;
        }

        return trimmed;
    }

    private static void RecordAuthAction(string action)
    {
        using Activity? activity = KernDiagnostics.AuthSource.StartActivity($"kern.auth.{action}");
        activity?.SetTag("kern.auth.action", action);

        TagList tags = new() { { "kern.auth.action", action } };
        KernDiagnostics.AuthEvents.Add(1, tags);
    }

    public void Dispose()
    {
        _userManager.Dispose();
        _identityStore.Dispose();
    }
}
