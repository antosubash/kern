using Kern.Core.Notifications;
using Npgsql;

namespace Kern.Data.Notifications;

public static class KernNotificationsValidator
{
    public static IReadOnlyList<string> CollectErrors(KernNotificationsDataOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        List<string> errors = [.. KernNotificationValidation.CollectOptionErrors(options.Core)];

        if (options.PostgresConnectionString is not null)
        {
            if (string.IsNullOrWhiteSpace(options.PostgresConnectionString))
            {
                errors.Add("Notifications PostgresConnectionString must not be empty or whitespace when specified.");
            }
            else
            {
                try
                {
                    NpgsqlConnectionStringBuilder builder = new(options.PostgresConnectionString);
                    if (string.IsNullOrWhiteSpace(builder.Host))
                    {
                        errors.Add("Notifications PostgresConnectionString is missing a Host value.");
                    }
                }
                catch (ArgumentException)
                {
                    // Omit raw connection string details so credentials never leak (Rule 14).
                    errors.Add("Notifications PostgresConnectionString is not a valid PostgreSQL connection string.");
                }
            }
        }

        return errors;
    }

    public static void Validate(KernNotificationsDataOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Kern notifications configuration: {string.Join(" ", errors)}");
        }
    }
}
