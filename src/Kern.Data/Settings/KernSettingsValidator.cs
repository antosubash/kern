using Kern.Core;
using Kern.Core.Settings;

namespace Kern.Data.Settings;

/// <summary>
/// Validates <see cref="KernSettingsOptions"/> and aggregates all startup errors without echoing secrets (Rule 14).
/// </summary>
public static class KernSettingsValidator
{
    public static IReadOnlyList<string> CollectErrors(KernSettingsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [.. options.CollectValidationErrors()];
        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);
        return errors;
    }

    public static void Validate(KernSettingsOptions options)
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
            errors.Add("Settings.PostgresConnectionString must not be empty or whitespace when specified.");
            return;
        }

        IReadOnlyList<string> pgErrors = KernPostgresValidator.CollectErrors(
            new KernPostgresOptions { ConnectionString = connectionString });

        foreach (string pgError in pgErrors)
        {
            if (pgError.StartsWith("ConnectionString", StringComparison.Ordinal))
            {
                errors.Add($"Settings.Postgres{pgError}");
            }
        }
    }
}
