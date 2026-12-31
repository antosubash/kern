namespace Kern.Core.Signing;

/// <summary>
/// Reason a signed URL failed verification. Never carries raw signatures or signing keys (Rule 14).
/// </summary>
public enum SignedUrlFailureReason
{
    None = 0,
    MissingSignature = 1,
    MissingExpires = 2,
    InvalidExpires = 3,
    Expired = 4,
    InvalidSignature = 5,
    UnknownKeyId = 6,
    AlreadyUsed = 7,
}

/// <summary>
/// Outcome of verifying a signed URL or HTTP request.
/// </summary>
public sealed record SignedUrlVerificationResult(
    bool IsValid,
    SignedUrlFailureReason FailureReason,
    DateTimeOffset? ExpiresAt = null)
{
    public static SignedUrlVerificationResult Success(DateTimeOffset expiresAt) =>
        new(true, SignedUrlFailureReason.None, expiresAt);

    public static SignedUrlVerificationResult Fail(SignedUrlFailureReason reason, DateTimeOffset? expiresAt = null) =>
        new(false, reason, expiresAt);
}

/// <summary>
/// Configuration options for <see cref="IKernUrlSigner"/> and <see cref="KernSigningPackage"/>.
/// </summary>
public sealed class KernSigningOptions
{
    public const string DefaultSignatureQueryParam = "signature";
    public const string DefaultExpiresQueryParam = "expires";
    public const string DefaultKeyIdQueryParam = "kid";

    /// <summary>
    /// Query parameter name holding the URL signature. Defaults to <c>signature</c>.
    /// </summary>
    public string SignatureQueryParam { get; set; } = DefaultSignatureQueryParam;

    /// <summary>
    /// Query parameter name holding the UTC Unix expiration timestamp in seconds. Defaults to <c>expires</c>.
    /// </summary>
    public string ExpiresQueryParam { get; set; } = DefaultExpiresQueryParam;

    /// <summary>
    /// Query parameter name holding the active key identifier when explicit <see cref="SigningKeys"/> are configured.
    /// Defaults to <c>kid</c>.
    /// </summary>
    public string KeyIdQueryParam { get; set; } = DefaultKeyIdQueryParam;

    /// <summary>
    /// Default lifetime applied when signing a URL without an explicit expiration. Defaults to 15 minutes.
    /// </summary>
    public TimeSpan DefaultLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Upper bound for any signed URL lifetime. Defaults to 30 days.
    /// </summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Maximum clock-skew tolerance applied during expiration verification. Defaults to 5 seconds.
    /// </summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Active key identifier in <see cref="SigningKeys"/> used to sign new URLs.
    /// Required when <see cref="SigningKeys"/> contains more than one key.
    /// </summary>
    public string? ActiveKeyId { get; set; }

    /// <summary>
    /// Optional explicit HMAC-SHA256 signing key ring (<c>keyId -&gt; secret</c>, minimum 32 characters per key).
    /// When empty, <see cref="KernUrlSigner"/> uses ASP.NET Core Data Protection (automatically multi-node when
    /// persisted to PostgreSQL via <c>KernAuthPackage</c>).
    /// </summary>
    public IDictionary<string, string> SigningKeys { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
