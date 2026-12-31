using Kern.Core;

namespace Kern.Data.Locks;

/// <summary>
/// Validates <see cref="KernLocksOptions"/> and aggregates all startup errors without echoing secrets (Rule 14).
/// </summary>
public static class KernLocksValidator
{
    public static IReadOnlyList<string> CollectErrors(KernLocksOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];
        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);
        return errors;
    }

    public static void Validate(KernLocksOptions options)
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
