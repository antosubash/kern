using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Kern.Core.Idempotency;

/// <summary>
/// Strict validation, SHA-256 hashing, and Rule 14 header allowlist/redaction helpers for HTTP idempotency.
/// </summary>
public static partial class KernIdempotencyValidation
{
    public const int HashHexLength = 64;

    private static readonly HashSet<string> _forbiddenResponseHeaders = new(
        [
            "Authorization",
            "Proxy-Authorization",
            "Cookie",
            "Set-Cookie",
            "Set-Cookie2",
            "X-Api-Key",
            "X-Auth-Token",
            "X-Csrf-Token",
            "X-Xsrf-Token",
            "WWW-Authenticate",
            "Proxy-Authenticate",
            "Content-Type",
            "Content-Length",
            "Transfer-Encoding",
            "Connection",
            "Keep-Alive",
            "Upgrade",
            "Trailer",
            "TE",
            "Date",
            "Server",
            "Host",
        ],
        StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\A[A-Za-z0-9._~:-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidKeyPattern();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256HexPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderNamePattern();

    public static bool IsUnsafeMethod(string method) =>
        HttpMethods.IsPost(method) ||
        HttpMethods.IsPut(method) ||
        HttpMethods.IsPatch(method) ||
        HttpMethods.IsDelete(method);

    public static bool IsValidHeaderName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.Length <= 128 &&
        HeaderNamePattern().IsMatch(name);

    public static bool TryValidateKey(string? rawKey, int maxKeyLength, out string? error)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            error = "Idempotency-Key header must not be empty or whitespace.";
            return false;
        }

        if (rawKey.Length > maxKeyLength)
        {
            error = $"Idempotency-Key header length must not exceed {maxKeyLength} characters.";
            return false;
        }

        if (!ValidKeyPattern().IsMatch(rawKey))
        {
            error = "Idempotency-Key header must contain only ASCII letters, digits, '.', '_', '~', ':', or '-'.";
            return false;
        }

        error = null;
        return true;
    }

    public static void ValidateScopeHash(string scopeHash)
    {
        if (string.IsNullOrEmpty(scopeHash) || !Sha256HexPattern().IsMatch(scopeHash))
        {
            throw new ArgumentException("Scope hash must be a 64-character lowercase hex SHA-256 digest.", nameof(scopeHash));
        }
    }

    public static void ValidateRequestHash(string requestHash)
    {
        if (string.IsNullOrEmpty(requestHash) || !Sha256HexPattern().IsMatch(requestHash))
        {
            throw new ArgumentException("Request hash must be a 64-character lowercase hex SHA-256 digest.", nameof(requestHash));
        }
    }

    public static void ValidateOwnerToken(Guid ownerToken)
    {
        if (ownerToken == Guid.Empty)
        {
            throw new ArgumentException("Owner token must not be empty.", nameof(ownerToken));
        }
    }

    public static void ValidateTtl(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero || ttl > IdempotencyDefaults.MaxTtl)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ttl),
                $"Idempotency TTL must be greater than zero and at most {IdempotencyDefaults.MaxTtl.TotalDays:F0} days.");
        }
    }

    public static void ValidateInFlightTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > IdempotencyDefaults.MaxInFlightTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                $"Idempotency in-flight timeout must be greater than zero and at most {IdempotencyDefaults.MaxInFlightTimeout.TotalMinutes:F0} minutes.");
        }
    }

    public static string ComputeScopeHash(string rawKey, string partitionKey, string method, string path)
    {
        ArgumentNullException.ThrowIfNull(rawKey);
        ArgumentNullException.ThrowIfNull(partitionKey);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendSegment(hasher, rawKey);
        AppendSegment(hasher, partitionKey);
        AppendSegment(hasher, method.ToUpperInvariant());
        AppendSegment(hasher, path);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    public static string ComputeRequestHash(
        string method,
        string path,
        string? queryString,
        string? contentType,
        ReadOnlySpan<byte> bodyHash)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendSegment(hasher, method.ToUpperInvariant());
        AppendSegment(hasher, path);
        AppendSegment(hasher, queryString ?? string.Empty);
        AppendSegment(hasher, NormalizeContentType(contentType));
        AppendRawSegment(hasher, bodyHash);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    public static string ComputeTelemetryHash(string rawKey)
    {
        ArgumentNullException.ThrowIfNull(rawKey);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
        return Convert.ToHexStringLower(hash)[..IdempotencyDefaults.TelemetryHashPrefixLength];
    }

    public static string ResolvePartitionKey(HttpContext httpContext, Func<HttpContext, string?>? customResolver)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (customResolver is not null)
        {
            string? resolved = customResolver(httpContext);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return $"custom:{resolved}";
            }
        }

        ClaimsPrincipal user = httpContext.User;
        if (user.Identity?.IsAuthenticated == true)
        {
            string? subject = user.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? user.FindFirstValue("sub");
            if (!string.IsNullOrWhiteSpace(subject))
            {
                return $"user:{subject}";
            }

            string? name = user.Identity.Name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return $"name:{name}";
            }

            string? sessionId = user.FindFirstValue("kern:sid");
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                return $"sid:{sessionId}";
            }

            return "auth:unknown";
        }

        return "anon";
    }

    public static Dictionary<string, string[]> FilterSafeResponseHeaders(
        IHeaderDictionary headers,
        ISet<string> allowedHeaders)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(allowedHeaders);

        Dictionary<string, string[]> filtered = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, StringValues> header in headers)
        {
            if (IsForbiddenResponseHeader(header.Key) || !allowedHeaders.Contains(header.Key))
            {
                continue;
            }

            string[] values = [.. header.Value.Where(static v => v is not null).Select(static v => v!)];
            if (values.Length > 0)
            {
                filtered[header.Key] = values;
            }
        }

        return filtered;
    }

    public static bool IsForbiddenResponseHeader(string name) =>
        _forbiddenResponseHeaders.Contains(name);

    public static bool ShouldCacheStatusCode(int statusCode) =>
        statusCode is >= 200 and < 500
            and not StatusCodes.Status401Unauthorized
            and not StatusCodes.Status403Forbidden
            and not StatusCodes.Status408RequestTimeout
            and not 425
            and not StatusCodes.Status429TooManyRequests;

    public static IdempotencyRecord CloneRecord(IdempotencyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        Dictionary<string, string[]> headersCopy = new(record.Headers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string[]> header in record.Headers)
        {
            if (IsForbiddenResponseHeader(header.Key))
            {
                continue;
            }

            headersCopy[header.Key] = [.. header.Value];
        }

        byte[] bodyCopy = record.Body.Length == 0 ? [] : [.. record.Body];
        return new IdempotencyRecord(record.StatusCode, record.ContentType, headersCopy, bodyCopy);
    }

    private static string NormalizeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return string.Empty;
        }

        if (MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsed) &&
            !string.IsNullOrWhiteSpace(parsed.MediaType))
        {
            return parsed.MediaType.Trim().ToUpperInvariant();
        }

        return contentType.Trim().ToUpperInvariant();
    }

    private static void AppendSegment(IncrementalHash hasher, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        AppendRawSegment(hasher, bytes);
    }

    private static void AppendRawSegment(IncrementalHash hasher, ReadOnlySpan<byte> bytes)
    {
        Span<byte> lengthPrefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lengthPrefix, bytes.Length);
        hasher.AppendData(lengthPrefix);
        hasher.AppendData(bytes);
    }
}
