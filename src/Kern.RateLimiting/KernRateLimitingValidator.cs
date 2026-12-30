using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Data;

namespace Kern.RateLimiting;

public static partial class KernRateLimitingValidator
{
    private const int _maxPolicyNameLength = 64;
    private const int _maxPartitionKeyLength = 256;
    private static readonly TimeSpan _minWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan _minStoreWindow = TimeSpan.FromMilliseconds(1);

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PolicyNamePattern();

    public static IReadOnlyList<string> CollectErrors(KernRateLimitingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];
        HashSet<string> seenPolicies = new(StringComparer.OrdinalIgnoreCase);

        foreach (KernRateLimitPolicyDefinition policy in options.PolicyEntries)
        {
            ValidatePolicy(policy, seenPolicies, errors);
        }

        ValidateGlobalPolicy(options.GlobalPolicy, seenPolicies, errors);
        ValidateExcludedPaths(options.ExcludedPaths, errors);
        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);

        return errors;
    }

    public static void Validate(KernRateLimitingOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    internal static void ValidateAcquireArguments(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        int permitCount)
    {
        // Never echo partition keys in exception messages (Rule 14).
        if (string.IsNullOrWhiteSpace(partitionKey))
        {
            throw new ArgumentException("Partition key must not be null, empty, or whitespace.", nameof(partitionKey));
        }

        if (partitionKey.Length > _maxPartitionKeyLength)
        {
            throw new ArgumentException(
                $"Partition key length must not exceed {_maxPartitionKeyLength} characters.",
                nameof(partitionKey));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);

        if (window < _minStoreWindow)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "Window must be at least 1 millisecond.");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitCount);
    }

    internal static void ValidatePartitionKey(string partitionKey)
    {
        // Never echo partition keys in exception messages (Rule 14).
        if (string.IsNullOrWhiteSpace(partitionKey))
        {
            throw new ArgumentException("Partition key must not be null, empty, or whitespace.", nameof(partitionKey));
        }

        if (partitionKey.Length > _maxPartitionKeyLength)
        {
            throw new ArgumentException(
                $"Partition key length must not exceed {_maxPartitionKeyLength} characters.",
                nameof(partitionKey));
        }
    }

    internal static (DateTimeOffset WindowStart, DateTimeOffset WindowEnd) ComputeFixedWindow(
        DateTimeOffset now,
        TimeSpan window)
    {
        long windowMs = Math.Max(1L, (long)Math.Ceiling(window.TotalMilliseconds));
        long epochMs = now.ToUnixTimeMilliseconds();
        long bucketStartMs = epochMs >= 0
            ? (epochMs / windowMs) * windowMs
            : ((epochMs - windowMs + 1) / windowMs) * windowMs;

        return (
            DateTimeOffset.FromUnixTimeMilliseconds(bucketStartMs),
            DateTimeOffset.FromUnixTimeMilliseconds(bucketStartMs + windowMs));
    }

    private static void ValidatePolicy(
        KernRateLimitPolicyDefinition policy,
        HashSet<string> seenPolicies,
        List<string> errors)
    {
        string label = string.IsNullOrWhiteSpace(policy.Name) ? "<empty>" : policy.Name;
        bool nameValid = true;

        if (string.IsNullOrWhiteSpace(policy.Name))
        {
            errors.Add("Rate limit policy name must not be null, empty, or whitespace.");
            nameValid = false;
        }
        else
        {
            if (policy.Name.Length > _maxPolicyNameLength)
            {
                errors.Add($"Rate limit policy '{label}' length must not exceed {_maxPolicyNameLength} characters.");
                nameValid = false;
            }

            if (!PolicyNamePattern().IsMatch(policy.Name))
            {
                errors.Add($"Rate limit policy '{label}' must start with a lowercase letter and contain only lowercase letters, digits, ':', '.', '_', or '-'.");
                nameValid = false;
            }

            if (!seenPolicies.Add(policy.Name))
            {
                errors.Add($"Rate limit policy '{label}' is registered more than once.");
            }
        }

        if (policy.PermitLimit <= 0)
        {
            errors.Add(nameValid
                ? $"Rate limit policy '{label}' PermitLimit must be greater than 0."
                : "Rate limit policy PermitLimit must be greater than 0.");
        }

        if (policy.Window < _minWindow || policy.Window > _maxWindow)
        {
            errors.Add(nameValid
                ? $"Rate limit policy '{label}' Window must be between 1 second and 7 days."
                : "Rate limit policy Window must be between 1 second and 7 days.");
        }

        if (policy.PartitionResolver is null)
        {
            errors.Add(nameValid
                ? $"Rate limit policy '{label}' PartitionResolver must not be null."
                : "Rate limit policy PartitionResolver must not be null.");
        }
    }

    private static void ValidateGlobalPolicy(
        string? globalPolicy,
        HashSet<string> seenPolicies,
        List<string> errors)
    {
        if (globalPolicy is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(globalPolicy))
        {
            errors.Add("GlobalPolicy must not be empty or whitespace when specified.");
            return;
        }

        if (!seenPolicies.Contains(globalPolicy))
        {
            errors.Add($"GlobalPolicy '{globalPolicy}' does not match any registered rate limit policy.");
        }
    }

    private static void ValidateExcludedPaths(IReadOnlyList<string> excludedPaths, List<string> errors)
    {
        foreach (string path in excludedPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                errors.Add("ExcludedPaths entries must not be null, empty, or whitespace.");
                continue;
            }

            if (!path.StartsWith('/', StringComparison.Ordinal))
            {
                errors.Add($"ExcludedPaths entry '{path}' must start with '/'.");
            }

            if (path.Contains('?', StringComparison.Ordinal) || path.Contains('#', StringComparison.Ordinal))
            {
                errors.Add($"ExcludedPaths entry '{path}' must not contain query strings or fragments.");
            }
        }
    }

    private static void ValidatePostgresConnectionString(string? connectionString, List<string> errors)
    {
        if (connectionString is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add("PostgresConnectionString must not be empty or whitespace when specified.");
            return;
        }

        try
        {
            KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });
        }
        catch (InvalidOperationException)
        {
            // Never echo raw connection strings or parser details (Rule 14).
            errors.Add("PostgresConnectionString must be a valid Npgsql connection string specifying Host and Database.");
        }
    }
}
