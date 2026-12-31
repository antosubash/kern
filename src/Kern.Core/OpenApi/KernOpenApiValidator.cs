using System.Text.RegularExpressions;

namespace Kern.Core.OpenApi;

/// <summary>
/// Validates <see cref="KernOpenApiOptions"/> and aggregates all startup problems at once (Rule 10).
/// </summary>
public static partial class KernOpenApiValidator
{
    public const int MaxDocumentNameLength = 64;
    public const int MaxTitleLength = 128;
    public const int MaxVersionLength = 64;
    public const int MaxSchemeNameLength = 64;

    public static IReadOnlyList<string> CollectErrors(KernOpenApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        ValidateDocumentName(options.DocumentName, errors);
        ValidateRootedPath(options.DocumentPath, "OpenApi.DocumentPath", errors);
        ValidateRootedPath(options.RoutePrefix, "OpenApi.RoutePrefix", errors);
        ValidateBoundedText(options.Version, "OpenApi.Version", MaxVersionLength, required: true, errors);
        ValidateBoundedText(options.Title, "OpenApi.Title", MaxTitleLength, required: false, errors);
        ValidateBearerSchemeName(options.BearerSchemeName, errors);
        ValidatePolicyName(options.RequireAuthorizationPolicy, errors);

        return errors;
    }

    public static void Validate(KernOpenApiOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    private static void ValidateDocumentName(string? name, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            errors.Add("OpenApi.DocumentName must not be null, empty, or whitespace.");
            return;
        }

        if (name.Length > MaxDocumentNameLength)
        {
            errors.Add($"OpenApi.DocumentName must not exceed {MaxDocumentNameLength} characters.");
        }

        if (!DocumentNameRegex().IsMatch(name))
        {
            errors.Add(
                $"OpenApi.DocumentName ('{name}') is invalid. Expected ASCII letters, digits, '.', '_', or '-', starting with a letter or digit.");
        }
    }

    private static void ValidateRootedPath(string? path, string settingName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            errors.Add($"{settingName} must not be null, empty, or whitespace.");
            return;
        }

        if (!path.StartsWith('/', StringComparison.Ordinal))
        {
            errors.Add($"{settingName} ('{path}') must start with '/'.");
        }

        if (path.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
        {
            errors.Add($"{settingName} ('{path}') must not contain whitespace or control characters.");
        }

        if (path.Contains('?', StringComparison.Ordinal) || path.Contains('#', StringComparison.Ordinal))
        {
            errors.Add($"{settingName} ('{path}') must not contain query strings or fragments.");
        }

        if (path.Contains("..", StringComparison.Ordinal) || path.Contains('\\', StringComparison.Ordinal))
        {
            errors.Add($"{settingName} ('{path}') must not contain path traversal segments or backslashes.");
        }
    }

    private static void ValidateBearerSchemeName(string? name, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            errors.Add("OpenApi.BearerSchemeName must not be null, empty, or whitespace.");
            return;
        }

        if (name.Length > MaxSchemeNameLength)
        {
            errors.Add($"OpenApi.BearerSchemeName must not exceed {MaxSchemeNameLength} characters.");
        }

        if (name.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
        {
            errors.Add($"OpenApi.BearerSchemeName ('{name}') must not contain whitespace or control characters.");
        }
    }

    private static void ValidatePolicyName(string? policy, List<string> errors)
    {
        if (policy is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(policy) || policy.Any(char.IsControl))
        {
            errors.Add("OpenApi.RequireAuthorizationPolicy must not be blank or contain control characters.");
        }
    }

    private static void ValidateBoundedText(
        string? value,
        string settingName,
        int maxLength,
        bool required,
        List<string> errors)
    {
        if (value is null)
        {
            if (required)
            {
                errors.Add($"{settingName} must not be null, empty, or whitespace.");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{settingName} must not be empty or whitespace.");
            return;
        }

        if (value.Length > maxLength)
        {
            errors.Add($"{settingName} must not exceed {maxLength} characters.");
        }

        if (value.Any(char.IsControl))
        {
            errors.Add($"{settingName} must not contain control characters.");
        }
    }

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentNameRegex();
}
