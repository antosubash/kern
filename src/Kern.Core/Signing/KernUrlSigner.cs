using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Kern.Core.Idempotency;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Kern.Core.Signing;

/// <summary>
/// Generates and verifies tamper-evident, time-limited signed URLs across multi-node clusters.
/// </summary>
public interface IKernUrlSigner
{
    string SignPath(
        string path,
        TimeSpan? lifetime = null,
        string? httpMethod = null,
        IEnumerable<KeyValuePair<string, string?>>? query = null);

    string SignPath(
        string path,
        DateTimeOffset expiresAt,
        string? httpMethod = null,
        IEnumerable<KeyValuePair<string, string?>>? query = null);

    SignedUrlVerificationResult VerifyPath(string signedPathAndQuery, string? httpMethod = null);

    SignedUrlVerificationResult VerifyRequest(HttpRequest request, bool ignoreHttpMethod = false);

    Task<SignedUrlVerificationResult> VerifyAndConsumeRequestAsync(
        HttpRequest request,
        bool singleUse = false,
        bool ignoreHttpMethod = false,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IKernUrlSigner"/> supporting explicit HMAC-SHA256 key rings (with key rotation)
/// and zero-config ASP.NET Core Data Protection key rings, plus optional single-use replay protection
/// via <see cref="IIdempotencyStore"/> (Rules 9, 11 &amp; 14).
/// </summary>
public sealed class KernUrlSigner : IKernUrlSigner
{
    private const string _dataProtectionPurpose = "Kern.UrlSigning.v1";
    private const string _anyMethodToken = "*";
    private static readonly IdempotencyRecord _consumedMarker = new(204, null, new Dictionary<string, string[]>(StringComparer.Ordinal), []);

    private readonly KernSigningOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IDataProtector? _protector;
    private readonly IIdempotencyStore? _idempotencyStore;
    private readonly Dictionary<string, byte[]>? _hmacKeys;
    private readonly string? _activeKeyId;
    private readonly byte[]? _activeKeyBytes;

    public KernUrlSigner(
        KernSigningOptions options,
        TimeProvider timeProvider,
        IDataProtectionProvider? dataProtectionProvider = null,
        IIdempotencyStore? idempotencyStore = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        KernSigningValidation.ValidateOptions(options);

        _options = options;
        _timeProvider = timeProvider;
        _idempotencyStore = idempotencyStore;

        if (options.SigningKeys.Count > 0)
        {
            _hmacKeys = new Dictionary<string, byte[]>(options.SigningKeys.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> entry in options.SigningKeys)
            {
                _hmacKeys[entry.Key] = Encoding.UTF8.GetBytes(entry.Value);
            }

            _activeKeyId = options.ActiveKeyId ?? options.SigningKeys.Keys.First();
            _activeKeyBytes = _hmacKeys[_activeKeyId];
        }
        else
        {
            if (dataProtectionProvider is null)
            {
                throw new InvalidOperationException(
                    "KernUrlSigner requires either KernSigningOptions.SigningKeys or an IDataProtectionProvider.");
            }

            _protector = dataProtectionProvider.CreateProtector(_dataProtectionPurpose);
        }
    }

    public string SignPath(
        string path,
        TimeSpan? lifetime = null,
        string? httpMethod = null,
        IEnumerable<KeyValuePair<string, string?>>? query = null)
    {
        TimeSpan effectiveLifetime = lifetime ?? _options.DefaultLifetime;
        if (effectiveLifetime <= TimeSpan.Zero || effectiveLifetime > _options.MaxLifetime)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lifetime),
                $"Signed URL lifetime must be greater than zero and at most {_options.MaxLifetime}.");
        }

        DateTimeOffset expiresAt = _timeProvider.GetUtcNow().Add(effectiveLifetime);
        return SignPath(path, expiresAt, httpMethod, query);
    }

    public string SignPath(
        string path,
        DateTimeOffset expiresAt,
        string? httpMethod = null,
        IEnumerable<KeyValuePair<string, string?>>? query = null)
    {
        string normalizedPath = KernSigningValidation.NormalizeAndValidatePath(path);
        string method = httpMethod == _anyMethodToken
            ? _anyMethodToken
            : KernSigningValidation.NormalizeHttpMethod(httpMethod);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        TimeSpan remaining = expiresAt - now;
        if (remaining <= TimeSpan.Zero || remaining > _options.MaxLifetime)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expiresAt),
                $"Signed URL expiration must be in the future and within {_options.MaxLifetime}.");
        }

        (string basePath, List<KeyValuePair<string, string>> parameters) = SplitPathAndQuery(normalizedPath, query);
        EnsureNoReservedParams(parameters);

        long expiresUnix = expiresAt.ToUnixTimeSeconds();
        parameters.Add(new KeyValuePair<string, string>(
            _options.ExpiresQueryParam,
            expiresUnix.ToString(CultureInfo.InvariantCulture)));

        if (_hmacKeys is not null && _hmacKeys.Count > 1 && _activeKeyId is not null)
        {
            parameters.Add(new KeyValuePair<string, string>(_options.KeyIdQueryParam, _activeKeyId));
        }

        string canonicalQuery = BuildCanonicalQuery(parameters);
        byte[] canonicalBytes = BuildCanonicalPayload(method, basePath, canonicalQuery, expiresUnix);
        string signature = ComputeSignature(canonicalBytes);

        return string.Concat(
            basePath,
            "?",
            canonicalQuery,
            "&",
            Uri.EscapeDataString(_options.SignatureQueryParam),
            "=",
            Uri.EscapeDataString(signature));
    }

    public SignedUrlVerificationResult VerifyPath(string signedPathAndQuery, string? httpMethod = null)
    {
        if (string.IsNullOrWhiteSpace(signedPathAndQuery) || !signedPathAndQuery.StartsWith('/', StringComparison.Ordinal))
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.MissingSignature);
        }

        string method = httpMethod == _anyMethodToken
            ? _anyMethodToken
            : KernSigningValidation.NormalizeHttpMethod(httpMethod);

        int queryIndex = signedPathAndQuery.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex < 0)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.MissingSignature);
        }

        string basePath = signedPathAndQuery[..queryIndex];
        string rawQuery = signedPathAndQuery[queryIndex..];
        Dictionary<string, StringValues> parsed = QueryHelpers.ParseQuery(rawQuery);
        return VerifyCore(basePath, parsed, method, out _);
    }

    public SignedUrlVerificationResult VerifyRequest(HttpRequest request, bool ignoreHttpMethod = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        string method = ignoreHttpMethod ? _anyMethodToken : KernSigningValidation.NormalizeHttpMethod(request.Method);
        return VerifyCore(request.Path.Value ?? "/", request.Query, method, out _);
    }

    public async Task<SignedUrlVerificationResult> VerifyAndConsumeRequestAsync(
        HttpRequest request,
        bool singleUse = false,
        bool ignoreHttpMethod = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string method = ignoreHttpMethod ? _anyMethodToken : KernSigningValidation.NormalizeHttpMethod(request.Method);
        SignedUrlVerificationResult verified = VerifyCore(request.Path.Value ?? "/", request.Query, method, out string? rawSignature);
        if (!verified.IsValid || !singleUse)
        {
            return verified;
        }

        if (_idempotencyStore is null)
        {
            throw new InvalidOperationException(
                "Single-use signed URLs require an IIdempotencyStore (register KernIdempotencyPackage or KernRedisPackage).");
        }

        string signatureDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawSignature!)));
        string scopeHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"kern:signed-url:{signatureDigest}")));
        Guid ownerToken = Guid.NewGuid();

        await _idempotencyStore.EnsureSchemaAsync(cancellationToken);
        IdempotencyClaimResult claim = await _idempotencyStore.TryClaimAsync(
            scopeHash,
            signatureDigest,
            ownerToken,
            TimeSpan.FromSeconds(30),
            cancellationToken);

        if (claim.State != IdempotencyClaimState.Claimed)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.AlreadyUsed, verified.ExpiresAt);
        }

        TimeSpan remaining = (verified.ExpiresAt!.Value + _options.ClockSkew) - _timeProvider.GetUtcNow();
        TimeSpan ttl = remaining < TimeSpan.FromSeconds(1)
            ? TimeSpan.FromSeconds(1)
            : remaining > IdempotencyDefaults.MaxTtl ? IdempotencyDefaults.MaxTtl : remaining;

        await _idempotencyStore.CompleteAsync(
            scopeHash,
            ownerToken,
            signatureDigest,
            _consumedMarker,
            ttl,
            cancellationToken);

        return verified;
    }

    private SignedUrlVerificationResult VerifyCore(
        string basePath,
        IEnumerable<KeyValuePair<string, StringValues>> query,
        string method,
        out string? rawSignature)
    {
        rawSignature = null;
        string? rawExpires = null;
        string? keyId = null;
        List<KeyValuePair<string, string>> canonicalParams = [];

        foreach (KeyValuePair<string, StringValues> entry in query)
        {
            if (string.Equals(entry.Key, _options.SignatureQueryParam, StringComparison.Ordinal))
            {
                if (entry.Value.Count != 1 || string.IsNullOrEmpty(entry.Value[0]))
                {
                    return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.MissingSignature);
                }

                rawSignature = entry.Value[0];
                continue;
            }

            if (string.Equals(entry.Key, _options.ExpiresQueryParam, StringComparison.Ordinal))
            {
                if (entry.Value.Count != 1 || string.IsNullOrEmpty(entry.Value[0]))
                {
                    return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidExpires);
                }

                rawExpires = entry.Value[0];
            }
            else if (string.Equals(entry.Key, _options.KeyIdQueryParam, StringComparison.Ordinal) && entry.Value.Count == 1)
            {
                keyId = entry.Value[0];
            }

            for (int i = 0; i < entry.Value.Count; i++)
            {
                canonicalParams.Add(new KeyValuePair<string, string>(entry.Key, entry.Value[i] ?? string.Empty));
            }
        }

        if (string.IsNullOrEmpty(rawSignature))
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.MissingSignature);
        }

        if (string.IsNullOrEmpty(rawExpires))
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.MissingExpires);
        }

        if (!long.TryParse(rawExpires, NumberStyles.Integer, CultureInfo.InvariantCulture, out long expiresUnix)
            || expiresUnix < 0)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidExpires);
        }

        DateTimeOffset expiresAt;
        try
        {
            expiresAt = DateTimeOffset.FromUnixTimeSeconds(expiresUnix);
        }
        catch (ArgumentOutOfRangeException)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidExpires);
        }

        if (_timeProvider.GetUtcNow() > expiresAt + _options.ClockSkew)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.Expired, expiresAt);
        }

        string canonicalQuery = BuildCanonicalQuery(canonicalParams);
        byte[] canonicalBytes = BuildCanonicalPayload(method, basePath, canonicalQuery, expiresUnix);

        if (_hmacKeys is not null)
        {
            return VerifyHmac(canonicalBytes, rawSignature, keyId, expiresAt);
        }

        return VerifyDataProtection(canonicalBytes, rawSignature, expiresAt);
    }

    private string ComputeSignature(byte[] canonicalBytes)
    {
        if (_activeKeyBytes is not null)
        {
            byte[] mac = HMACSHA256.HashData(_activeKeyBytes, canonicalBytes);
            return WebEncoders.Base64UrlEncode(mac);
        }

        byte[] digest = SHA256.HashData(canonicalBytes);
        byte[] protectedBytes = _protector!.Protect(digest);
        return WebEncoders.Base64UrlEncode(protectedBytes);
    }

    private SignedUrlVerificationResult VerifyHmac(
        byte[] canonicalBytes,
        string rawSignature,
        string? keyId,
        DateTimeOffset expiresAt)
    {
        byte[]? candidateMac;
        try
        {
            candidateMac = WebEncoders.Base64UrlDecode(rawSignature);
        }
        catch (FormatException)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidSignature, expiresAt);
        }

        if (candidateMac.Length != SHA256.HashSizeInBytes)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidSignature, expiresAt);
        }

        if (!string.IsNullOrEmpty(keyId))
        {
            if (!_hmacKeys!.TryGetValue(keyId, out byte[]? keyBytes))
            {
                return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.UnknownKeyId, expiresAt);
            }

            byte[] expected = HMACSHA256.HashData(keyBytes, canonicalBytes);
            return CryptographicOperations.FixedTimeEquals(expected, candidateMac)
                ? SignedUrlVerificationResult.Success(expiresAt)
                : SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidSignature, expiresAt);
        }

        // Single-key or legacy URL without kid: check all keys in the ring without short-circuiting.
        bool matched = false;
        foreach (byte[] keyBytes in _hmacKeys!.Values)
        {
            byte[] expected = HMACSHA256.HashData(keyBytes, canonicalBytes);
            matched |= CryptographicOperations.FixedTimeEquals(expected, candidateMac);
        }

        return matched
            ? SignedUrlVerificationResult.Success(expiresAt)
            : SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidSignature, expiresAt);
    }

    private SignedUrlVerificationResult VerifyDataProtection(
        byte[] canonicalBytes,
        string rawSignature,
        DateTimeOffset expiresAt)
    {
        byte[] protectedBytes;
        try
        {
            protectedBytes = WebEncoders.Base64UrlDecode(rawSignature);
        }
        catch (FormatException)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidSignature, expiresAt);
        }

        byte[] unprotectedDigest;
        try
        {
            unprotectedDigest = _protector!.Unprotect(protectedBytes);
        }
        catch (CryptographicException)
        {
            return SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidSignature, expiresAt);
        }

        byte[] expectedDigest = SHA256.HashData(canonicalBytes);
        return CryptographicOperations.FixedTimeEquals(expectedDigest, unprotectedDigest)
            ? SignedUrlVerificationResult.Success(expiresAt)
            : SignedUrlVerificationResult.Fail(SignedUrlFailureReason.InvalidSignature, expiresAt);
    }

    private void EnsureNoReservedParams(List<KeyValuePair<string, string>> parameters)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            string key = parameters[i].Key;
            if (string.Equals(key, _options.SignatureQueryParam, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, _options.ExpiresQueryParam, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, _options.KeyIdQueryParam, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Query parameter '{key}' is reserved by KernUrlSigner.");
            }
        }
    }

    private static (string BasePath, List<KeyValuePair<string, string>> Parameters) SplitPathAndQuery(
        string path,
        IEnumerable<KeyValuePair<string, string?>>? extraQuery)
    {
        List<KeyValuePair<string, string>> parameters = [];
        int queryIndex = path.IndexOf('?', StringComparison.Ordinal);
        string basePath = queryIndex >= 0 ? path[..queryIndex] : path;

        if (queryIndex >= 0 && queryIndex + 1 < path.Length)
        {
            Dictionary<string, StringValues> parsed = QueryHelpers.ParseQuery(path[queryIndex..]);
            foreach (KeyValuePair<string, StringValues> entry in parsed)
            {
                for (int i = 0; i < entry.Value.Count; i++)
                {
                    parameters.Add(new KeyValuePair<string, string>(entry.Key, entry.Value[i] ?? string.Empty));
                }
            }
        }

        if (extraQuery is not null)
        {
            foreach (KeyValuePair<string, string?> entry in extraQuery)
            {
                if (string.IsNullOrEmpty(entry.Key))
                {
                    throw new ArgumentException("Query parameter key cannot be blank.", nameof(extraQuery));
                }

                parameters.Add(new KeyValuePair<string, string>(entry.Key, entry.Value ?? string.Empty));
            }
        }

        return (basePath, parameters);
    }

    private static string BuildCanonicalQuery(List<KeyValuePair<string, string>> parameters)
    {
        parameters.Sort(static (left, right) =>
        {
            int byKey = string.Compare(left.Key, right.Key, StringComparison.Ordinal);
            return byKey != 0 ? byKey : string.Compare(left.Value, right.Value, StringComparison.Ordinal);
        });

        StringBuilder sb = new(parameters.Count * 24);
        for (int i = 0; i < parameters.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('&');
            }

            sb.Append(Uri.EscapeDataString(parameters[i].Key));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(parameters[i].Value));
        }

        return sb.ToString();
    }

    private static byte[] BuildCanonicalPayload(string method, string basePath, string canonicalQuery, long expiresUnix)
    {
        string payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{method}\n{basePath}\n{canonicalQuery}\n{expiresUnix}");
        return Encoding.UTF8.GetBytes(payload);
    }
}
