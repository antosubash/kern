using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Data;

namespace Kern.Auth;

public static partial class KernAuthValidator
{
    private const int _maxPathLength = 256;

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CookieNamePattern();

    public static void Validate(KernAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (string.IsNullOrWhiteSpace(options.ApplicationName))
        {
            errors.Add("ApplicationName must not be null, empty, or whitespace.");
        }

        if (!IsValidCookieName(options.CookieName))
        {
            errors.Add($"CookieName '{options.CookieName}' must match '^[A-Za-z0-9._-]{{1,64}}$'.");
        }

        ValidatePath(options.LoginPath, "LoginPath", allowRoot: false, errors);
        ValidatePath(options.ApiPrefix, "ApiPrefix", allowRoot: true, errors);

        if (options.SessionLifetime <= TimeSpan.Zero)
        {
            errors.Add("SessionLifetime must be greater than zero.");
        }

        if (!Enum.IsDefined(options.SameSite))
        {
            errors.Add($"SameSite value '{options.SameSite}' is not defined.");
        }

        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static bool IsValidCookieName(string? name) =>
        !string.IsNullOrEmpty(name) && CookieNamePattern().IsMatch(name);

    private static void ValidatePath(string? path, string name, bool allowRoot, List<string> errors)
    {
        if (string.IsNullOrEmpty(path))
        {
            errors.Add($"{name} must not be null or empty.");
            return;
        }

        if (!path.StartsWith('/', StringComparison.Ordinal))
        {
            errors.Add($"{name} must start with '/'.");
        }

        if (!allowRoot && path.Length < 2)
        {
            errors.Add($"{name} must be at least 2 characters and must not be '/'.");
        }

        if (path.Length > _maxPathLength)
        {
            errors.Add($"{name} length must not exceed {_maxPathLength} characters.");
        }

        if (path.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
        {
            errors.Add($"{name} must not contain whitespace or control characters.");
        }

        if (path.Contains('?', StringComparison.Ordinal) || path.Contains('#', StringComparison.Ordinal))
        {
            errors.Add($"{name} must not contain '?' or '#'.");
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
            KernPostgresValidator.Validate(new KernPostgresOptions
            {
                ConnectionString = connectionString,
            });
        }
        catch (InvalidOperationException ex)
        {
            // KernPostgresValidator never echoes raw connection string keys or values.
            errors.Add(ex.Message);
        }
    }
}
