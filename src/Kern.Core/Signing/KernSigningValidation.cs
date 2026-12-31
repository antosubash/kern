namespace Kern.Core.Signing;

/// <summary>
/// Strict Rule 11 &amp; 14 validation helpers for <see cref="KernSigningOptions"/> and signed URL inputs.
/// </summary>
public static class KernSigningValidation
{
    public const int MinSigningKeyLength = 32;
    public const int MaxKeyIdLength = 64;
    public const int MaxQueryParamNameLength = 64;
    public const int MaxPathLength = 2048;
    public static readonly TimeSpan AbsoluteMaxLifetime = TimeSpan.FromDays(365);
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    public static void ValidateOptions(KernSigningOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        ValidateParamName(options.SignatureQueryParam, nameof(options.SignatureQueryParam));
        ValidateParamName(options.ExpiresQueryParam, nameof(options.ExpiresQueryParam));
        ValidateParamName(options.KeyIdQueryParam, nameof(options.KeyIdQueryParam));

        if (string.Equals(options.SignatureQueryParam, options.ExpiresQueryParam, StringComparison.OrdinalIgnoreCase)
            || string.Equals(options.SignatureQueryParam, options.KeyIdQueryParam, StringComparison.OrdinalIgnoreCase)
            || string.Equals(options.ExpiresQueryParam, options.KeyIdQueryParam, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "SignatureQueryParam, ExpiresQueryParam, and KeyIdQueryParam must be distinct.",
                nameof(options));
        }

        if (options.MaxLifetime <= TimeSpan.Zero || options.MaxLifetime > AbsoluteMaxLifetime)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"Signing MaxLifetime must be greater than zero and at most {AbsoluteMaxLifetime.TotalDays:0} days.");
        }

        if (options.DefaultLifetime <= TimeSpan.Zero || options.DefaultLifetime > options.MaxLifetime)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Signing DefaultLifetime must be greater than zero and at most MaxLifetime.");
        }

        if (options.ClockSkew < TimeSpan.Zero || options.ClockSkew > MaxClockSkew)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"Signing ClockSkew must be between 0 seconds and {MaxClockSkew.TotalMinutes:0} minutes.");
        }

        if (options.SigningKeys.Count == 0)
        {
            if (options.ActiveKeyId is not null)
            {
                throw new ArgumentException(
                    "ActiveKeyId cannot be set when SigningKeys is empty.",
                    nameof(options));
            }

            return;
        }

        foreach (KeyValuePair<string, string> entry in options.SigningKeys)
        {
            ValidateKeyId(entry.Key, nameof(options.SigningKeys));

            if (string.IsNullOrEmpty(entry.Value) || entry.Value.Length < MinSigningKeyLength)
            {
                throw new ArgumentException(
                    $"Signing key '{entry.Key}' must be at least {MinSigningKeyLength} characters long.",
                    nameof(options));
            }
        }

        if (options.SigningKeys.Count > 1 && string.IsNullOrWhiteSpace(options.ActiveKeyId))
        {
            throw new ArgumentException(
                "ActiveKeyId must be specified when SigningKeys contains more than one key.",
                nameof(options));
        }

        if (options.ActiveKeyId is not null && !options.SigningKeys.ContainsKey(options.ActiveKeyId))
        {
            throw new ArgumentException(
                $"ActiveKeyId '{options.ActiveKeyId}' does not exist in SigningKeys.",
                nameof(options));
        }
    }

    public static string NormalizeAndValidatePath(string path, string paramName = "path")
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.Length > MaxPathLength
            || !path.StartsWith('/', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Signed URL path must start with '/' and be at most {MaxPathLength} characters.",
                paramName);
        }

        foreach (char c in path)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c == '#')
            {
                throw new ArgumentException(
                    "Signed URL path cannot contain whitespace, control characters, or fragments ('#').",
                    paramName);
            }
        }

        return path;
    }

    public static string NormalizeHttpMethod(string? httpMethod)
    {
        if (string.IsNullOrWhiteSpace(httpMethod))
        {
            return "GET";
        }

        string trimmed = httpMethod.Trim();
        if (trimmed.Length > 16)
        {
            throw new ArgumentException("HTTP method is too long.", nameof(httpMethod));
        }

        foreach (char c in trimmed)
        {
            if (!char.IsAsciiLetter(c))
            {
                throw new ArgumentException("HTTP method must contain only ASCII letters.", nameof(httpMethod));
            }
        }

        return trimmed.ToUpperInvariant();
    }

    private static void ValidateParamName(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxQueryParamNameLength)
        {
            throw new ArgumentException(
                $"{paramName} must be between 1 and {MaxQueryParamNameLength} characters.",
                paramName);
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-')
            {
                throw new ArgumentException(
                    $"{paramName} may contain only ASCII letters, digits, '_', and '-'.",
                    paramName);
            }
        }
    }

    private static void ValidateKeyId(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxKeyIdLength)
        {
            throw new ArgumentException(
                $"Signing key ID must be between 1 and {MaxKeyIdLength} characters.",
                paramName);
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-' && c != '.')
            {
                throw new ArgumentException(
                    $"Signing key ID '{value}' may contain only ASCII letters, digits, '_', '-', and '.'.",
                    paramName);
            }
        }
    }
}
