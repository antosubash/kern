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

        if (options.EmailVerificationTokenLifetime <= TimeSpan.Zero)
        {
            errors.Add("EmailVerificationTokenLifetime must be greater than zero.");
        }

        if (options.PasswordResetTokenLifetime <= TimeSpan.Zero)
        {
            errors.Add("PasswordResetTokenLifetime must be greater than zero.");
        }

        ValidateMfaAndPasskeyOptions(options, errors);

        if (!Enum.IsDefined(options.SameSite))
        {
            errors.Add($"SameSite value '{options.SameSite}' is not defined.");
        }

        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);
        ValidateExternalProviders(options, errors);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static bool IsValidCookieName(string? name) =>
        !string.IsNullOrEmpty(name) && CookieNamePattern().IsMatch(name);

    public static bool IsValidSchemeName(string? name) =>
        !string.IsNullOrEmpty(name) && CookieNamePattern().IsMatch(name);

    private static void ValidateExternalProviders(KernAuthOptions options, List<string> errors)
    {
        HashSet<string> seenSchemes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenCallbackPaths = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < options.OAuthProviders.Count; i++)
        {
            KernOAuthProviderOptions provider = options.OAuthProviders[i];
            string label = string.IsNullOrWhiteSpace(provider.Scheme)
                ? $"OAuthProviders[{i}]"
                : $"OAuth provider '{provider.Scheme}'";

            ValidateProviderScheme(provider.Scheme, label, seenSchemes, errors);
            ValidateProviderCredentials(provider.ClientId, provider.ClientSecret, label, errors);
            ValidateProviderCallbackPath(provider.CallbackPath, options.LoginPath, label, seenCallbackPaths, errors);
            ValidateEndpointUri(provider.AuthorizationEndpoint, $"{label}.AuthorizationEndpoint", requireHttps: false, errors);
            ValidateEndpointUri(provider.TokenEndpoint, $"{label}.TokenEndpoint", requireHttps: false, errors);

            if (provider.UserInformationEndpoint is not null)
            {
                ValidateEndpointUri(provider.UserInformationEndpoint, $"{label}.UserInformationEndpoint", requireHttps: false, errors);
            }

            ValidateScopes(provider.Scopes, label, errors);
        }

        for (int i = 0; i < options.OidcProviders.Count; i++)
        {
            KernOidcProviderOptions provider = options.OidcProviders[i];
            string label = string.IsNullOrWhiteSpace(provider.Scheme)
                ? $"OidcProviders[{i}]"
                : $"OIDC provider '{provider.Scheme}'";

            ValidateProviderScheme(provider.Scheme, label, seenSchemes, errors);
            ValidateProviderCredentials(provider.ClientId, provider.ClientSecret, label, errors);
            ValidateProviderCallbackPath(provider.CallbackPath, options.LoginPath, label, seenCallbackPaths, errors);
            ValidateEndpointUri(provider.Authority, $"{label}.Authority", provider.RequireHttpsMetadata, errors);
            ValidateScopes(provider.Scopes, label, errors);
        }
    }

    private static void ValidateProviderScheme(
        string? scheme,
        string label,
        HashSet<string> seenSchemes,
        List<string> errors)
    {
        if (!IsValidSchemeName(scheme))
        {
            errors.Add($"{label}: Scheme '{scheme}' must match '^[A-Za-z0-9._-]{{1,64}}$'.");
            return;
        }

        if (string.Equals(scheme, KernAuthDefaults.AuthenticationScheme, StringComparison.OrdinalIgnoreCase)
            || string.Equals(scheme, KernAuthDefaults.ApiTokenScheme, StringComparison.OrdinalIgnoreCase)
            || string.Equals(scheme, KernAuthDefaults.SmartScheme, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{label}: Scheme '{scheme}' collides with a reserved Kern authentication scheme.");
            return;
        }

        if (!seenSchemes.Add(scheme!))
        {
            errors.Add($"{label}: Duplicate external authentication scheme '{scheme}'.");
        }
    }

    private static void ValidateProviderCredentials(
        string? clientId,
        string? clientSecret,
        string label,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            errors.Add($"{label}: ClientId must not be null, empty, or whitespace.");
        }

        // Never echo ClientSecret in validation messages (Rule 14).
        if (string.IsNullOrWhiteSpace(clientSecret))
        {
            errors.Add($"{label}: ClientSecret must not be null, empty, or whitespace.");
        }
    }

    private static void ValidateProviderCallbackPath(
        string? callbackPath,
        string? loginPath,
        string label,
        HashSet<string> seenCallbackPaths,
        List<string> errors)
    {
        int before = errors.Count;
        ValidatePath(callbackPath, $"{label}.CallbackPath", allowRoot: false, errors);
        if (errors.Count > before || string.IsNullOrEmpty(callbackPath))
        {
            return;
        }

        if (!string.IsNullOrEmpty(loginPath)
            && string.Equals(callbackPath, loginPath, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{label}.CallbackPath must not equal LoginPath '{loginPath}'.");
        }

        if (!seenCallbackPaths.Add(callbackPath))
        {
            errors.Add($"{label}.CallbackPath '{callbackPath}' is already registered by another external provider.");
        }
    }

    private static void ValidateEndpointUri(string? value, string name, bool requireHttps, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{name} must not be null, empty, or whitespace.");
            return;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            // Never echo the raw URI value in case it contains embedded credentials or query tokens (Rule 14).
            errors.Add($"{name} must be a valid absolute HTTP or HTTPS URI.");
            return;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errors.Add($"{name} must not contain embedded userinfo credentials.");
        }

        if (requireHttps && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{name} must use HTTPS when RequireHttpsMetadata is enabled.");
        }
    }

    private static void ValidateScopes(IList<string> scopes, string label, List<string> errors)
    {
        for (int i = 0; i < scopes.Count; i++)
        {
            string? scope = scopes[i];
            if (string.IsNullOrWhiteSpace(scope) || scope.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            {
                errors.Add($"{label}.Scopes[{i}] must be a non-empty token without whitespace or control characters.");
            }
        }
    }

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

    private static void ValidateMfaAndPasskeyOptions(KernAuthOptions options, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(options.TotpIssuer))
        {
            errors.Add("TotpIssuer must not be null, empty, or whitespace.");
        }
        else if (options.TotpIssuer.Length > 128
            || options.TotpIssuer.Contains(':', StringComparison.Ordinal)
            || options.TotpIssuer.Any(char.IsControl))
        {
            errors.Add("TotpIssuer must be at most 128 characters and must not contain ':' or control characters.");
        }

        if (options.TotpAllowedDriftSteps is < 0 or > 2)
        {
            errors.Add("TotpAllowedDriftSteps must be between 0 and 2.");
        }

        if (options.RecoveryCodeCount is < 1 or > 32)
        {
            errors.Add("RecoveryCodeCount must be between 1 and 32.");
        }

        if (options.PasskeyChallengeLifetime <= TimeSpan.Zero
            || options.PasskeyChallengeLifetime > TimeSpan.FromMinutes(30))
        {
            errors.Add("PasskeyChallengeLifetime must be greater than zero and at most 30 minutes.");
        }

        if (options.PasskeyServerDomain is not null)
        {
            string domain = options.PasskeyServerDomain;
            if (string.IsNullOrWhiteSpace(domain)
                || domain.Length > 253
                || domain.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch))
                || domain.Contains("://", StringComparison.Ordinal)
                || domain.Contains('/', StringComparison.Ordinal)
                || domain.Contains('?', StringComparison.Ordinal)
                || domain.Contains('#', StringComparison.Ordinal)
                || domain.Contains(':', StringComparison.Ordinal)
                || Uri.CheckHostName(domain) == UriHostNameType.Unknown)
            {
                errors.Add("PasskeyServerDomain must be a valid bare hostname without scheme, port, or path.");
            }
        }
    }
}
