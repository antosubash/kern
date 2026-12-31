using Kern.Core;
using Kern.Core.Permissions;

namespace Kern.Data.Permissions;

/// <summary>
/// Validates <see cref="KernPermissionsOptions"/> and aggregates all startup errors without echoing secrets (Rule 14).
/// </summary>
public static class KernPermissionsValidator
{
    public static IReadOnlyList<string> CollectErrors(KernPermissionsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [.. options.CollectValidationErrors()];
        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);
        return errors;
    }

    public static void Validate(KernPermissionsOptions options)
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
            errors.Add("Permissions.PostgresConnectionString must not be empty or whitespace when specified.");
            return;
        }

        IReadOnlyList<string> pgErrors = KernPostgresValidator.CollectErrors(
            new KernPostgresOptions { ConnectionString = connectionString });

        foreach (string pgError in pgErrors)
        {
            if (pgError.StartsWith("ConnectionString", StringComparison.Ordinal))
            {
                errors.Add($"Permissions.Postgres{pgError}");
            }
        }
    }
}
