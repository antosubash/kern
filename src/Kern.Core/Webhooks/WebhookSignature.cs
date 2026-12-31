using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kern.Core.Webhooks;

/// <summary>
/// HMAC-SHA256 webhook payload signing, strict header parsing, timestamp tolerance checks,
/// constant-time signature verification, and SHA-256 replay/telemetry hashing helpers.
/// </summary>
public static class WebhookSignature
{
    private const int _hmacBytes = 32;
    private const int _hmacHexLength = 64;
    private static readonly byte[] _dotSeparator = [(byte)'.'];

    /// <summary>
    /// Computes the lowercase hex HMAC-SHA256 signature over <c>{timestampUnixSeconds}.{payload}</c>.
    /// </summary>
    public static string ComputeSignatureHex(
        string secret,
        long timestampUnixSeconds,
        ReadOnlySpan<byte> payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);

        Span<byte> digest = stackalloc byte[_hmacBytes];
        ComputeSignatureBytes(secret, timestampUnixSeconds, payload, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Formats a Stripe-style combined timestamped signature header: <c>t=&lt;unix&gt;,v1=&lt;hex&gt;</c>.
    /// </summary>
    public static string FormatTimestampedHeader(long timestampUnixSeconds, string signatureHex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signatureHex);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"t={timestampUnixSeconds},v1={signatureHex}");
    }

    /// <summary>
    /// Parses a <c>t=&lt;unix&gt;,v1=&lt;hex&gt;[,v1=&lt;hex&gt;]</c> signature header strictly,
    /// rejecting duplicate timestamps, unknown keys, malformed tokens, or invalid hex digests (Rule 11).
    /// </summary>
    public static bool TryParseTimestampedHeader(
        string? headerValue,
        out long timestampUnixSeconds,
        out IReadOnlyList<string> signatures,
        out string? error)
    {
        timestampUnixSeconds = 0;
        signatures = [];

        if (string.IsNullOrWhiteSpace(headerValue))
        {
            error = "Webhook signature header must not be empty or whitespace.";
            return false;
        }

        long? parsedTimestamp = null;
        List<string> parsedSignatures = [];

        ReadOnlySpan<char> remaining = headerValue.AsSpan();
        while (!remaining.IsEmpty)
        {
            int commaIndex = remaining.IndexOf(',');
            ReadOnlySpan<char> segment = commaIndex >= 0
                ? remaining[..commaIndex]
                : remaining;
            remaining = commaIndex >= 0
                ? remaining[(commaIndex + 1)..]
                : ReadOnlySpan<char>.Empty;

            segment = segment.Trim();
            if (segment.IsEmpty)
            {
                error = "Webhook signature header contains an empty segment.";
                return false;
            }

            int equalsIndex = segment.IndexOf('=');
            if (equalsIndex <= 0 || equalsIndex == segment.Length - 1)
            {
                error = "Webhook signature header segments must use 'key=value' format.";
                return false;
            }

            ReadOnlySpan<char> key = segment[..equalsIndex].Trim();
            ReadOnlySpan<char> value = segment[(equalsIndex + 1)..].Trim();

            if (key.SequenceEqual("t"))
            {
                if (parsedTimestamp.HasValue)
                {
                    error = "Webhook signature header must not contain multiple 't' timestamp entries.";
                    return false;
                }

                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long ts))
                {
                    error = "Webhook signature timestamp 't' must be a non-negative Unix epoch integer in seconds.";
                    return false;
                }

                parsedTimestamp = ts;
            }
            else if (key.SequenceEqual("v1"))
            {
                if (!IsValidHexSignature(value))
                {
                    error = "Webhook signature 'v1' value must be a 64-character hex HMAC-SHA256 digest.";
                    return false;
                }

                parsedSignatures.Add(value.ToString());
            }
            else
            {
                error = $"Unknown webhook signature header parameter '{key.ToString()}'.";
                return false;
            }
        }

        if (!parsedTimestamp.HasValue)
        {
            error = "Webhook signature header is missing required 't' timestamp parameter.";
            return false;
        }

        if (parsedSignatures.Count == 0)
        {
            error = "Webhook signature header is missing required 'v1' signature parameter.";
            return false;
        }

        timestampUnixSeconds = parsedTimestamp.Value;
        signatures = parsedSignatures;
        error = null;
        return true;
    }

    /// <summary>
    /// Parses a standalone <c>&lt;hex&gt;</c> or <c>sha256=&lt;hex&gt;</c> signature header value.
    /// </summary>
    public static bool TryParseHexSignature(
        string? headerValue,
        out string signatureHex,
        out string? error)
    {
        signatureHex = string.Empty;

        if (string.IsNullOrWhiteSpace(headerValue))
        {
            error = "Webhook signature header must not be empty or whitespace.";
            return false;
        }

        ReadOnlySpan<char> trimmed = headerValue.AsSpan().Trim();
        if (trimmed.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["sha256=".Length..];
        }

        if (!IsValidHexSignature(trimmed))
        {
            error = "Webhook signature must be a 64-character hex HMAC-SHA256 digest (optionally prefixed with 'sha256=').";
            return false;
        }

        signatureHex = trimmed.ToString();
        error = null;
        return true;
    }

    /// <summary>
    /// Parses a standalone Unix epoch seconds timestamp header strictly.
    /// </summary>
    public static bool TryParseTimestampHeader(
        string? headerValue,
        out long timestampUnixSeconds,
        out string? error)
    {
        timestampUnixSeconds = 0;

        if (string.IsNullOrWhiteSpace(headerValue) ||
            !long.TryParse(headerValue.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long ts))
        {
            error = "Webhook timestamp header must be a non-negative Unix epoch integer in seconds.";
            return false;
        }

        timestampUnixSeconds = ts;
        error = null;
        return true;
    }

    /// <summary>
    /// Verifies that the signed timestamp is within <paramref name="tolerance"/> both in the past and future.
    /// </summary>
    public static bool IsTimestampWithinTolerance(
        long timestampUnixSeconds,
        DateTimeOffset now,
        TimeSpan tolerance)
    {
        DateTimeOffset signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(timestampUnixSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        TimeSpan difference = signedAt >= now ? signedAt - now : now - signedAt;
        return difference <= tolerance;
    }

    /// <summary>
    /// Verifies whether any candidate hex signature matches any active secret using
    /// <see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>.
    /// </summary>
    public static bool VerifyAny(
        IReadOnlyList<string> secrets,
        long timestampUnixSeconds,
        ReadOnlySpan<byte> payload,
        IReadOnlyList<string> candidateHexSignatures,
        out string? matchedSignatureHex)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(candidateHexSignatures);

        Span<byte> expected = stackalloc byte[_hmacBytes];
        Span<byte> candidateBytes = stackalloc byte[_hmacBytes];
        bool matched = false;
        string? firstMatched = null;

        for (int secretIndex = 0; secretIndex < secrets.Count; secretIndex++)
        {
            string secret = secrets[secretIndex];
            if (string.IsNullOrEmpty(secret))
            {
                continue;
            }

            ComputeSignatureBytes(secret, timestampUnixSeconds, payload, expected);

            for (int sigIndex = 0; sigIndex < candidateHexSignatures.Count; sigIndex++)
            {
                string candidateHex = candidateHexSignatures[sigIndex];
                if (candidateHex.Length != _hmacHexLength ||
                    Convert.FromHexString(candidateHex, candidateBytes, out _, out int written) != System.Buffers.OperationStatus.Done ||
                    written != _hmacBytes)
                {
                    continue;
                }

                if (CryptographicOperations.FixedTimeEquals(expected, candidateBytes))
                {
                    matched = true;
                    firstMatched ??= Convert.ToHexStringLower(candidateBytes);
                }
            }
        }

        CryptographicOperations.ZeroMemory(expected);
        CryptographicOperations.ZeroMemory(candidateBytes);
        matchedSignatureHex = firstMatched;
        return matched;
    }

    /// <summary>
    /// Computes the SHA-256 hex digest of a raw webhook payload for replay checking.
    /// </summary>
    public static string ComputePayloadHash(ReadOnlySpan<byte> payload)
    {
        Span<byte> hash = stackalloc byte[_hmacBytes];
        _ = SHA256.HashData(payload, hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Computes a length-prefixed SHA-256 replay scope hash scoped to the scheme and delivery ID
    /// (or signature + payload hash when no delivery ID header is present) so raw secrets,
    /// delivery IDs, and payloads never enter <c>IIdempotencyStore</c> keys (Rule 14).
    /// </summary>
    public static string ComputeReplayScopeHash(
        string scheme,
        string? deliveryId,
        string matchedSignatureHex,
        string payloadHash)
    {
        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendLengthPrefixed(hasher, "kern-webhook-replay-v1");
        AppendLengthPrefixed(hasher, scheme);
        if (!string.IsNullOrEmpty(deliveryId))
        {
            AppendLengthPrefixed(hasher, "id");
            AppendLengthPrefixed(hasher, deliveryId);
        }
        else
        {
            AppendLengthPrefixed(hasher, "sig");
            AppendLengthPrefixed(hasher, matchedSignatureHex);
            AppendLengthPrefixed(hasher, payloadHash);
        }

        Span<byte> hash = stackalloc byte[_hmacBytes];
        _ = hasher.GetHashAndReset(hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Computes a truncated SHA-256 hex identifier safe for logs, traces, and metrics (Rule 14).
    /// </summary>
    public static string ComputeTelemetryHash(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> hash = stackalloc byte[_hmacBytes];
        _ = SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash)[..WebhookDefaults.TelemetryHashPrefixLength];
    }

    private static void ComputeSignatureBytes(
        string secret,
        long timestampUnixSeconds,
        ReadOnlySpan<byte> payload,
        Span<byte> destination)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            using IncrementalHash hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, keyBytes);
            Span<byte> timestampBytes = stackalloc byte[32];
            bool formatted = timestampUnixSeconds.TryFormat(timestampBytes, out int written, provider: CultureInfo.InvariantCulture);
            if (!formatted)
            {
                throw new InvalidOperationException("Failed to format webhook timestamp.");
            }

            hmac.AppendData(timestampBytes[..written]);
            hmac.AppendData(_dotSeparator);
            if (!payload.IsEmpty)
            {
                hmac.AppendData(payload);
            }

            _ = hmac.GetHashAndReset(destination);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static bool IsValidHexSignature(ReadOnlySpan<char> value)
    {
        if (value.Length != _hmacHexLength)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool isHex = (c >= '0' && c <= '9') ||
                (c >= 'a' && c <= 'f') ||
                (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static void AppendLengthPrefixed(IncrementalHash hasher, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        Span<byte> lengthPrefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lengthPrefix, utf8.Length);
        hasher.AppendData(lengthPrefix);
        hasher.AppendData(utf8);
    }
}
