using System.Globalization;

namespace Kern.Core.Localization;

/// <summary>
/// Configuration options for <see cref="KernLocalizationPackage"/> and <see cref="IKernLocalizer"/>.
/// </summary>
public sealed class KernLocalizationOptions
{
    public const string DefaultCultureName = "en";
    public const string DefaultCultureClaimType = "kern:locale";
    public const string DefaultCultureCookieName = "kern.locale";
    public const string DefaultQueryParamName = "lang";

    public string DefaultCulture { get; set; } = DefaultCultureName;

    public IList<string> SupportedCultures { get; } = [DefaultCultureName];

    public string CultureClaimType { get; set; } = DefaultCultureClaimType;

    public string CultureCookieName { get; set; } = DefaultCultureCookieName;

    public string? QueryParamName { get; set; } = DefaultQueryParamName;

    public string? ResourcesPath { get; set; }

    public bool ThrowOnMissingKey { get; set; }

    public IDictionary<string, Dictionary<string, string>> InlineCatalogs { get; } =
        new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

    public KernLocalizationOptions AddCatalog(string culture, IReadOnlyDictionary<string, string> messages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(culture);
        ArgumentNullException.ThrowIfNull(messages);

        if (!InlineCatalogs.TryGetValue(culture, out Dictionary<string, string>? existing))
        {
            existing = new Dictionary<string, string>(StringComparer.Ordinal);
            InlineCatalogs[culture] = existing;
        }

        foreach (KeyValuePair<string, string> entry in messages)
        {
            existing[entry.Key] = entry.Value;
        }

        return this;
    }
}

/// <summary>
/// Strict Rule 11 startup validation for <see cref="KernLocalizationOptions"/>.
/// </summary>
public static class KernLocalizationValidation
{
    public const int MaxCultureNameLength = 35;

    public static void ValidateOptions(KernLocalizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        ValidateCultureTag(options.DefaultCulture, nameof(options.DefaultCulture));

        if (options.SupportedCultures.Count == 0)
        {
            throw new ArgumentException("SupportedCultures must contain at least one culture.", nameof(options));
        }

        HashSet<string> supported = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < options.SupportedCultures.Count; i++)
        {
            string tag = options.SupportedCultures[i];
            ValidateCultureTag(tag, $"{nameof(options.SupportedCultures)}[{i}]");
            supported.Add(tag);
        }

        if (!supported.Contains(options.DefaultCulture))
        {
            throw new ArgumentException(
                $"DefaultCulture '{options.DefaultCulture}' must be included in SupportedCultures.",
                nameof(options));
        }

        ValidateToken(options.CultureClaimType, nameof(options.CultureClaimType), allowColon: true);
        ValidateToken(options.CultureCookieName, nameof(options.CultureCookieName), allowColon: false);

        if (options.QueryParamName is not null)
        {
            ValidateToken(options.QueryParamName, nameof(options.QueryParamName), allowColon: false);
        }

        if (options.ResourcesPath is not null)
        {
            if (string.IsNullOrWhiteSpace(options.ResourcesPath)
                || options.ResourcesPath.Contains("..", StringComparison.Ordinal))
            {
                throw new ArgumentException("ResourcesPath cannot be blank or contain path traversal ('..').", nameof(options));
            }
        }

        foreach (string catalogCulture in options.InlineCatalogs.Keys)
        {
            ValidateCultureTag(catalogCulture, nameof(options.InlineCatalogs));
        }
    }

    public static CultureInfo ValidateCultureTag(string? tag, string paramName)
    {
        if (string.IsNullOrWhiteSpace(tag) || tag.Length > MaxCultureNameLength)
        {
            throw new ArgumentException($"Culture tag must be between 1 and {MaxCultureNameLength} characters.", paramName);
        }

        foreach (char c in tag)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                throw new ArgumentException($"Culture tag '{tag}' contains invalid characters.", paramName);
            }
        }

        try
        {
            CultureInfo info = CultureInfo.GetCultureInfo(tag);
            if (string.IsNullOrWhiteSpace(info.Name))
            {
                throw new ArgumentException($"Culture tag '{tag}' cannot be the invariant culture.", paramName);
            }

            return info;
        }
        catch (CultureNotFoundException ex)
        {
            throw new ArgumentException($"Unsupported culture tag '{tag}'.", paramName, ex);
        }
    }

    private static void ValidateToken(string value, string paramName, bool allowColon)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64)
        {
            throw new ArgumentException($"{paramName} must be between 1 and 64 characters.", paramName);
        }

        foreach (char c in value)
        {
            bool ok = char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || (allowColon && c == ':');
            if (!ok)
            {
                throw new ArgumentException($"{paramName} contains invalid characters.", paramName);
            }
        }
    }
}
