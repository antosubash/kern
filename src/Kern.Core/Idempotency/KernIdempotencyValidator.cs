namespace Kern.Core.Idempotency;

/// <summary>
/// Validates <see cref="KernIdempotencyOptions"/> and aggregates all startup problems at once (Rule 10).
/// </summary>
public static class KernIdempotencyValidator
{
    public static IReadOnlyList<string> CollectErrors(KernIdempotencyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (!KernIdempotencyValidation.IsValidHeaderName(options.HeaderName))
        {
            errors.Add("HeaderName must be a valid HTTP header token containing only ASCII letters, digits, or '-'.");
        }

        if (!KernIdempotencyValidation.IsValidHeaderName(options.ReplayedHeaderName))
        {
            errors.Add("ReplayedHeaderName must be a valid HTTP header token containing only ASCII letters, digits, or '-'.");
        }

        if (string.Equals(options.HeaderName, options.ReplayedHeaderName, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("HeaderName and ReplayedHeaderName must be distinct.");
        }

        if (options.Ttl <= TimeSpan.Zero || options.Ttl > IdempotencyDefaults.MaxTtl)
        {
            errors.Add($"Ttl must be greater than zero and at most {IdempotencyDefaults.MaxTtl.TotalDays:F0} days.");
        }

        if (options.InFlightTimeout <= TimeSpan.Zero || options.InFlightTimeout > IdempotencyDefaults.MaxInFlightTimeout)
        {
            errors.Add(
                $"InFlightTimeout must be greater than zero and at most {IdempotencyDefaults.MaxInFlightTimeout.TotalMinutes:F0} minutes.");
        }

        if (options.MaxKeyLength is < 1 or > IdempotencyDefaults.AbsoluteMaxKeyLength)
        {
            errors.Add($"MaxKeyLength must be between 1 and {IdempotencyDefaults.AbsoluteMaxKeyLength}.");
        }

        if (options.MaxResponseBytes is < 1 or > IdempotencyDefaults.AbsoluteMaxResponseBytes)
        {
            errors.Add($"MaxResponseBytes must be between 1 and {IdempotencyDefaults.AbsoluteMaxResponseBytes} bytes.");
        }

        if (options.MaxRequestBodyBytes is < 1 or > IdempotencyDefaults.AbsoluteMaxRequestBodyBytes)
        {
            errors.Add($"MaxRequestBodyBytes must be between 1 and {IdempotencyDefaults.AbsoluteMaxRequestBodyBytes} bytes.");
        }

        foreach (string header in options.AllowedResponseHeaders)
        {
            if (!KernIdempotencyValidation.IsValidHeaderName(header))
            {
                errors.Add("AllowedResponseHeaders must contain only valid HTTP header names.");
                break;
            }
        }

        return errors;
    }

    public static void Validate(KernIdempotencyOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }
}
