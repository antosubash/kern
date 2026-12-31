using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Core.Diagnostics;

namespace Kern.Storage;

public static partial class KernStorageValidator
{
    private const long _maxAllowedUploadBytes = 5L * 1024 * 1024 * 1024;
    private const int _maxKeyLength = 512;
    private const int _maxKeyPrefixLength = 128;
    private const int _maxMetadataEntries = 32;
    private const int _maxMetadataKeyLength = 64;
    private const int _maxMetadataValueLength = 1024;
    private const int _maxDownloadFileNameLength = 255;
    private static readonly TimeSpan _maxSigV4Lifetime = TimeSpan.FromDays(7);
    private static readonly Uri _defaultLocalSignedBaseUri = new("https://localhost/_kern/storage");

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex BucketNamePattern();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegionPattern();

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9!#$&^_.+-]{0,63}/[a-zA-Z0-9][a-zA-Z0-9!#$&^_.+-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MediaTypePattern();

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MetadataKeyPattern();

    [GeneratedRegex(@"\A[a-zA-Z0-9._-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeySegmentPattern();

    public static IReadOnlyList<string> CollectErrors(KernStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (options.Driver.HasValue && !Enum.IsDefined(options.Driver.Value))
        {
            errors.Add("Driver must be a supported KernStorageDriver value.");
        }

        if (options.MaxUploadBytes is < 1 or > _maxAllowedUploadBytes)
        {
            errors.Add($"MaxUploadBytes must be between 1 and {_maxAllowedUploadBytes}.");
        }

        if (options.DefaultSignedUrlLifetime <= TimeSpan.Zero)
        {
            errors.Add("DefaultSignedUrlLifetime must be greater than zero.");
        }

        if (options.MaxSignedUrlLifetime <= TimeSpan.Zero || options.MaxSignedUrlLifetime > _maxSigV4Lifetime)
        {
            errors.Add("MaxSignedUrlLifetime must be greater than zero and at most 7 days.");
        }
        else if (options.DefaultSignedUrlLifetime > TimeSpan.Zero && options.DefaultSignedUrlLifetime > options.MaxSignedUrlLifetime)
        {
            errors.Add("DefaultSignedUrlLifetime must be less than or equal to MaxSignedUrlLifetime.");
        }

        if (options.AllowedContentTypes.Count == 0)
        {
            errors.Add("AllowedContentTypes must contain at least one valid media type.");
        }
        else
        {
            foreach (string mediaType in options.AllowedContentTypes)
            {
                if (string.IsNullOrWhiteSpace(mediaType) || !MediaTypePattern().IsMatch(mediaType.Trim()))
                {
                    errors.Add("AllowedContentTypes contains an invalid media type entry.");
                    break;
                }
            }
        }

        ValidateKeyPrefix(options.KeyPrefix, errors);
        ValidateLocalSignedUrlBaseUri(options.LocalSignedUrlBaseUri, errors);

        if (options.SigningSecret is not null && string.IsNullOrWhiteSpace(options.SigningSecret))
        {
            errors.Add("SigningSecret must not be empty or whitespace when specified.");
        }

        if (options.PostgresConnectionString is not null && string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            errors.Add("PostgresConnectionString must not be empty or whitespace when specified.");
        }

        KernStorageDriver resolvedDriver = options.Driver.HasValue && Enum.IsDefined(options.Driver.Value)
            ? options.Driver.Value
            : options.ResolveDriver();

        if (resolvedDriver == KernStorageDriver.S3)
        {
            ValidateS3Options(options.S3, errors);
        }
        else if (resolvedDriver == KernStorageDriver.Local)
        {
            ValidateLocalRootPath(options.LocalRootPath, errors);
        }

        return errors;
    }

    public static void Validate(KernStorageOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static string ValidateAndNormalizeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new StorageValidationException("Storage key must not be null, empty, or whitespace.");
        }

        if (key.Length > _maxKeyLength)
        {
            throw new StorageValidationException($"Storage key length must not exceed {_maxKeyLength} characters.");
        }

        if (key.Contains('\0', StringComparison.Ordinal) || key.Contains('\\', StringComparison.Ordinal))
        {
            throw new StorageValidationException("Storage key contains forbidden path characters.");
        }

        foreach (char ch in key)
        {
            if (char.IsControl(ch))
            {
                throw new StorageValidationException("Storage key must not contain control characters.");
            }
        }

        if (key[0] == '/' || key[^1] == '/')
        {
            throw new StorageValidationException("Storage key must not start or end with '/'.");
        }

        string[] segments = key.Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0 ||
                string.Equals(segment, ".", StringComparison.Ordinal) ||
                string.Equals(segment, "..", StringComparison.Ordinal) ||
                !KeySegmentPattern().IsMatch(segment))
            {
                throw new StorageValidationException("Storage key contains an invalid or unsafe path segment.");
            }
        }

        return key;
    }

    public static string ApplyKeyPrefix(string normalizedKey, string? keyPrefix)
    {
        if (string.IsNullOrEmpty(keyPrefix))
        {
            return normalizedKey;
        }

        return $"{keyPrefix}/{normalizedKey}";
    }

    public static string ValidateContentType(string? contentType, KernStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string raw = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim();

        foreach (char ch in raw)
        {
            if (char.IsControl(ch))
            {
                throw new StorageValidationException("Content-Type must not contain control characters.");
            }
        }

        int semicolonIndex = raw.IndexOf(';', StringComparison.Ordinal);
        string mediaType = semicolonIndex >= 0 ? raw[..semicolonIndex].Trim() : raw;

        if (!MediaTypePattern().IsMatch(mediaType))
        {
            throw new StorageValidationException("Content-Type must be a valid MIME media type (type/subtype).");
        }

        if (!options.AllowedContentTypes.Contains(mediaType))
        {
            throw new StorageValidationException($"Content-Type '{mediaType}' is not allowed by storage policy.");
        }

#pragma warning disable CA1308 // MIME media types are canonically lowercase per RFC 2045.
        return mediaType.ToLowerInvariant();
#pragma warning restore CA1308
    }

    public static IReadOnlyDictionary<string, string> ValidateCustomMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return StorageObjectMetadata.EmptyMetadata;
        }

        if (metadata.Count > _maxMetadataEntries)
        {
            throw new StorageValidationException($"Custom metadata cannot exceed {_maxMetadataEntries} entries.");
        }

        Dictionary<string, string> normalized = new(metadata.Count, StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in metadata)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > _maxMetadataKeyLength || !MetadataKeyPattern().IsMatch(key))
            {
                throw new StorageValidationException("Custom metadata contains an invalid key.");
            }

            if (value is null || value.Length > _maxMetadataValueLength || ContainsControlChars(value))
            {
                throw new StorageValidationException("Custom metadata contains an invalid value.");
            }

#pragma warning disable CA1308 // Object storage metadata keys (e.g. x-amz-meta-*) are canonically lowercase.
            normalized[key.ToLowerInvariant()] = value;
#pragma warning restore CA1308
        }

        return new ReadOnlyDictionary<string, string>(normalized);
    }

    public static TimeSpan ValidateSignedUrlLifetime(TimeSpan? requested, KernStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        TimeSpan lifetime = requested ?? options.DefaultSignedUrlLifetime;
        if (lifetime <= TimeSpan.Zero || lifetime > options.MaxSignedUrlLifetime)
        {
            throw new StorageValidationException(
                $"Signed URL lifetime must be greater than zero and at most {options.MaxSignedUrlLifetime.ToString("c", CultureInfo.InvariantCulture)}.");
        }

        return lifetime;
    }

    public static string? ValidateDownloadFileName(string? fileName)
    {
        if (fileName is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Length > _maxDownloadFileNameLength ||
            ContainsControlChars(fileName) ||
            fileName.Contains('/', StringComparison.Ordinal) ||
            fileName.Contains('\\', StringComparison.Ordinal) ||
            fileName.Contains('"', StringComparison.Ordinal) ||
            fileName.Contains(';', StringComparison.Ordinal))
        {
            throw new StorageValidationException("DownloadFileName contains forbidden characters or exceeds the maximum length.");
        }

        return fileName.Trim();
    }

    public static string FormatRedactedUri(Uri? uri)
    {
        if (uri is null)
        {
            return "(default)";
        }

        if (!uri.IsAbsoluteUri)
        {
            return "(invalid)";
        }

        string portPart = uri.IsDefaultPort
            ? string.Empty
            : $":{uri.Port.ToString(CultureInfo.InvariantCulture)}";

        return $"{uri.GetLeftPart(UriPartial.Scheme)}{uri.Host}{portPart}{uri.AbsolutePath}";
    }

    public static bool VerifySignedUrl(
        Uri signedUrl,
        string expectedKey,
        string expectedMethod,
        string signingSecret,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signingSecret);

        byte[] signingKey = SHA256.HashData(Encoding.UTF8.GetBytes(signingSecret));
        return VerifySignedUrl(signedUrl, expectedKey, expectedMethod, signingKey, now);
    }

    public static bool VerifySignedUrl(
        Uri signedUrl,
        string expectedKey,
        string expectedMethod,
        byte[] signingKey,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(signedUrl);
        ArgumentNullException.ThrowIfNull(signingKey);

        if (!signedUrl.IsAbsoluteUri || string.IsNullOrEmpty(signedUrl.Query))
        {
            return false;
        }

        Dictionary<string, string> query = ParseQueryString(signedUrl.Query);
        if (!query.TryGetValue("method", out string? method) ||
            !query.TryGetValue("expires", out string? expiresRaw) ||
            !query.TryGetValue("sig", out string? providedSig) ||
            !string.Equals(method, expectedMethod, StringComparison.Ordinal) ||
            !long.TryParse(expiresRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long expiresUnix))
        {
            return false;
        }

        if (now.ToUnixTimeSeconds() > expiresUnix)
        {
            return false;
        }

        string normalizedKey;
        try
        {
            normalizedKey = ValidateAndNormalizeKey(expectedKey);
        }
        catch (StorageValidationException)
        {
            return false;
        }

        string contentType = query.TryGetValue("contentType", out string? ct) ? ct : string.Empty;
        string download = query.TryGetValue("download", out string? dl) ? dl : string.Empty;

        string expectedSig = ComputeSignature(signingKey, expectedMethod, normalizedKey, expiresUnix, contentType, download);
        byte[] providedBytes = Encoding.UTF8.GetBytes(providedSig);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedSig);

        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    internal static StorageSignedUrl BuildLocalSignedUrl(
        string normalizedKey,
        string method,
        TimeSpan lifetime,
        string? contentType,
        string? downloadFileName,
        Uri? baseUri,
        byte[] signingKey,
        TimeProvider timeProvider)
    {
        DateTimeOffset expiresAt = timeProvider.GetUtcNow().Add(lifetime);
        long expiresUnix = expiresAt.ToUnixTimeSeconds();
        string sig = ComputeSignature(signingKey, method, normalizedKey, expiresUnix, contentType ?? string.Empty, downloadFileName ?? string.Empty);

        Uri root = baseUri ?? _defaultLocalSignedBaseUri;
        string baseString = root.GetLeftPart(UriPartial.Path).TrimEnd('/');
        string encodedKey = string.Join('/', normalizedKey.Split('/').Select(Uri.EscapeDataString));

        StringBuilder query = new();
        query.Append("method=").Append(Uri.EscapeDataString(method));
        query.Append("&expires=").Append(expiresUnix.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(contentType))
        {
            query.Append("&contentType=").Append(Uri.EscapeDataString(contentType));
        }

        if (!string.IsNullOrEmpty(downloadFileName))
        {
            query.Append("&download=").Append(Uri.EscapeDataString(downloadFileName));
        }

        query.Append("&sig=").Append(Uri.EscapeDataString(sig));

        return new StorageSignedUrl(new Uri($"{baseString}/{encodedKey}?{query}"), expiresAt, method);
    }

    internal static byte[] ResolveSigningKey(KernStorageOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.SigningSecret))
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(options.SigningSecret));
        }

        return RandomNumberGenerator.GetBytes(32);
    }

    internal static Activity? StartStorageActivity(string driver, string operation)
    {
        Activity? activity = KernDiagnostics.StorageSource.StartActivity($"kern.storage.{operation}");
        activity?.SetTag("kern.storage.driver", driver);
        activity?.SetTag("kern.storage.operation", operation);
        return activity;
    }

    internal static void CompleteStorageActivity(Activity? activity, string driver, string operation, string outcome, long? bytes = null)
    {
        activity?.SetTag("kern.storage.outcome", outcome);

        TagList tags = new()
        {
            { "kern.storage.driver", driver },
            { "kern.storage.operation", operation },
            { "kern.storage.outcome", outcome },
        };
        KernDiagnostics.StorageOperations.Add(1, tags);

        if (bytes is > 0)
        {
            KernDiagnostics.StorageBytes.Add(bytes.Value, tags);
        }
    }

    private static string ComputeSignature(
        byte[] signingKey,
        string method,
        string key,
        long expiresUnix,
        string contentType,
        string downloadFileName)
    {
        string payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{method}\n{key}\n{expiresUnix}\n{contentType}\n{downloadFileName}");
        byte[] hash = HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(payload));
        return Convert.ToBase64String(hash)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        ReadOnlySpan<char> span = query.AsSpan();
        if (span.StartsWith("?", StringComparison.Ordinal))
        {
            span = span[1..];
        }

        foreach (Range part in span.Split('&'))
        {
            ReadOnlySpan<char> pair = span[part];
            if (pair.IsEmpty)
            {
                continue;
            }

            int eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string name = Uri.UnescapeDataString(pair[..eq].ToString());
            string value = Uri.UnescapeDataString(pair[(eq + 1)..].ToString());
            result[name] = value;
        }

        return result;
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateKeyPrefix(string? keyPrefix, List<string> errors)
    {
        if (keyPrefix is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(keyPrefix))
        {
            errors.Add("KeyPrefix must not be empty or whitespace when specified.");
            return;
        }

        if (keyPrefix.Length > _maxKeyPrefixLength)
        {
            errors.Add($"KeyPrefix length must not exceed {_maxKeyPrefixLength} characters.");
        }

        try
        {
            _ = ValidateAndNormalizeKey(keyPrefix);
        }
        catch (StorageValidationException)
        {
            errors.Add("KeyPrefix must consist of safe path segments without leading/trailing slashes or traversal tokens.");
        }
    }

    private static void ValidateLocalSignedUrlBaseUri(Uri? uri, List<string> errors)
    {
        if (uri is null)
        {
            return;
        }

        if (!uri.IsAbsoluteUri ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            errors.Add("LocalSignedUrlBaseUri must be an absolute http/https URI without userinfo, query, or fragment.");
        }
    }

    private static void ValidateLocalRootPath(string? rootPath, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            errors.Add("LocalRootPath is required when using the Local storage driver.");
            return;
        }

        if (rootPath.Contains('\0', StringComparison.Ordinal))
        {
            errors.Add("LocalRootPath must not contain null characters.");
        }
    }

    private static void ValidateS3Options(KernS3StorageOptions? s3, List<string> errors)
    {
        if (s3 is null)
        {
            errors.Add("S3 options are required when using the S3 storage driver.");
            return;
        }

        if (string.IsNullOrWhiteSpace(s3.Bucket) || !BucketNamePattern().IsMatch(s3.Bucket))
        {
            errors.Add("S3.Bucket must be a valid DNS-compliant bucket name (3-63 lowercase letters, digits, '.', or '-').");
        }

        if (string.IsNullOrWhiteSpace(s3.Region) || !RegionPattern().IsMatch(s3.Region))
        {
            errors.Add("S3.Region must be a non-empty lowercase region identifier (for example 'us-east-1' or 'auto').");
        }

        if (s3.ServiceUrl is not null)
        {
            if (!s3.ServiceUrl.IsAbsoluteUri ||
                (s3.ServiceUrl.Scheme != Uri.UriSchemeHttp && s3.ServiceUrl.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(s3.ServiceUrl.UserInfo) ||
                !string.IsNullOrEmpty(s3.ServiceUrl.Query) ||
                !string.IsNullOrEmpty(s3.ServiceUrl.Fragment))
            {
                errors.Add("S3.ServiceUrl must be an absolute http/https URI without userinfo, query, or fragment.");
            }
        }

        bool hasAccessKey = !string.IsNullOrWhiteSpace(s3.AccessKeyId);
        bool hasSecretKey = !string.IsNullOrWhiteSpace(s3.SecretAccessKey);
        if (hasAccessKey != hasSecretKey)
        {
            errors.Add("S3.AccessKeyId and S3.SecretAccessKey must both be set or both omitted.");
        }
    }
}
