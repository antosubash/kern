using Npgsql;

namespace Kern.Data;

public static class KernPostgresValidator
{
    public static void Validate(KernPostgresOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        IReadOnlyList<string> errors = CollectErrors(options);

        if (errors.Count > 0)
        {
            string noun = errors.Count == 1 ? "error" : "errors";
            string formatted = string.Join(
                Environment.NewLine,
                errors.Select(static error => $"  - {error}"));

            throw new InvalidOperationException(
                $"PostgreSQL configuration failed with {errors.Count} {noun}:{Environment.NewLine}{formatted}");
        }
    }

    internal static IReadOnlyList<string> CollectErrors(KernPostgresOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            errors.Add("ConnectionString must not be null, empty, or whitespace.");
        }
        else
        {
            ValidateConnectionString(options.ConnectionString, errors);
        }

        if (options.MaxRetryCount < 0)
        {
            errors.Add("MaxRetryCount must be greater than or equal to 0.");
        }

        if (options.CommandTimeoutSeconds is <= 0)
        {
            errors.Add("CommandTimeoutSeconds must be greater than 0.");
        }

        return errors;
    }

    private static void ValidateConnectionString(string connectionString, List<string> errors)
    {
        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // Never propagate the parser message because it can echo connection string keys or values.
            errors.Add("ConnectionString is not a valid Npgsql connection string.");
            return;
        }

        if (string.IsNullOrWhiteSpace(builder.Host))
        {
            errors.Add("ConnectionString must specify a Host.");
        }

        if (string.IsNullOrWhiteSpace(builder.Database))
        {
            errors.Add("ConnectionString must specify a Database.");
        }
    }
}
