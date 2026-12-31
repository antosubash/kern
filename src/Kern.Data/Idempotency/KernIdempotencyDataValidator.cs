using Kern.Core;
using Kern.Core.Idempotency;

namespace Kern.Data.Idempotency;

/// <summary>
/// Validates <see cref="KernIdempotencyOptions"/> including optional PostgreSQL connection settings
/// and aggregates all startup problems at once without echoing secrets (Rules 10 and 14).
/// </summary>
public static class KernIdempotencyDataValidator
{
    public static IReadOnlyList<string> CollectErrors(KernIdempotencyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [.. KernIdempotencyValidator.CollectErrors(options)];
        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);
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

        IReadOnlyList<string> pgErrors = KernPostgresValidator.CollectErrors(
            new KernPostgresOptions { ConnectionString = connectionString });

        foreach (string pgError in pgErrors)
        {
            if (pgError.StartsWith("ConnectionString", StringComparison.Ordinal))
            {
                errors.Add($"Postgres{pgError}");
            }
        }
    }
}
