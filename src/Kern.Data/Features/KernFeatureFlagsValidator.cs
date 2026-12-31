using Kern.Core;
using Kern.Core.Features;

namespace Kern.Data.Features;

/// <summary>
/// Validates <see cref="KernFeatureFlagsOptions"/> and aggregates all startup errors without echoing secrets (Rule 14).
/// </summary>
public static class KernFeatureFlagsValidator
{
    public static IReadOnlyList<string> CollectErrors(KernFeatureFlagsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [.. KernFeatureFlagValidation.CollectErrors(options)];
        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);
        return errors;
    }

    public static void Validate(KernFeatureFlagsOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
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
            errors.Add("FeatureFlags.PostgresConnectionString must not be empty or whitespace when specified.");
            return;
        }

        IReadOnlyList<string> pgErrors = KernPostgresValidator.CollectErrors(
            new KernPostgresOptions { ConnectionString = connectionString });

        foreach (string pgError in pgErrors)
        {
            if (pgError.StartsWith("ConnectionString", StringComparison.Ordinal))
            {
                errors.Add($"FeatureFlags.Postgres{pgError}");
            }
        }
    }
}
