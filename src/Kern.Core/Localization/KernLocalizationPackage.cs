using System.Collections.Frozen;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;

namespace Kern.Core.Localization;

/// <summary>
/// Resolves the request's <see cref="CultureInfo"/> strictly against the allowlisted
/// <see cref="KernLocalizationOptions.SupportedCultures"/> (query -> claim -> cookie -> Accept-Language -> default)
/// and sets <see cref="CultureInfo.CurrentCulture"/> / <see cref="CultureInfo.CurrentUICulture"/> so
/// <c>KernUiContext</c>, <see cref="IKernLocalizer"/>, and Razor/Inertia views stay synchronized.
/// </summary>
public sealed class KernLocalizationMiddleware
{
    private readonly RequestDelegate _next;
    private readonly KernLocalizationOptions _options;
    private readonly CultureInfo _defaultCulture;
    private readonly FrozenDictionary<string, CultureInfo> _supported;

    public KernLocalizationMiddleware(RequestDelegate next, KernLocalizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(options);
        KernLocalizationValidation.ValidateOptions(options);

        _next = next;
        _options = options;
        _defaultCulture = CultureInfo.GetCultureInfo(options.DefaultCulture);

        Dictionary<string, CultureInfo> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (string tag in options.SupportedCultures)
        {
            CultureInfo info = CultureInfo.GetCultureInfo(tag);
            map[info.Name] = info;
            map.TryAdd(info.TwoLetterISOLanguageName, info);
        }

        _supported = map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        CultureInfo resolved = ResolveCulture(context);
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;

        CultureInfo.CurrentCulture = resolved;
        CultureInfo.CurrentUICulture = resolved;
        try
        {
            await _next(context);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private CultureInfo ResolveCulture(HttpContext context)
    {
        if (!string.IsNullOrEmpty(_options.QueryParamName)
            && context.Request.Query.TryGetValue(_options.QueryParamName, out var queryVal)
            && queryVal.Count == 1
            && TryMatchSupported(queryVal[0], out CultureInfo? fromQuery))
        {
            return fromQuery;
        }

        string? claimVal = context.User.FindFirstValue(_options.CultureClaimType);
        if (TryMatchSupported(claimVal, out CultureInfo? fromClaim))
        {
            return fromClaim;
        }

        if (context.Request.Cookies.TryGetValue(_options.CultureCookieName, out string? cookieVal)
            && TryMatchSupported(cookieVal, out CultureInfo? fromCookie))
        {
            return fromCookie;
        }

        IList<StringWithQualityHeaderValue> acceptLanguages = context.Request.GetTypedHeaders().AcceptLanguage;
        if (acceptLanguages is { Count: > 0 })
        {
            CultureInfo? best = null;
            double bestQuality = -1;

            for (int i = 0; i < acceptLanguages.Count; i++)
            {
                double q = acceptLanguages[i].Quality ?? 1.0;
                if (q <= 0 || q <= bestQuality)
                {
                    continue;
                }

                string? lang = acceptLanguages[i].Value.Value;
                if (TryMatchSupported(lang, out CultureInfo? candidate))
                {
                    best = candidate;
                    bestQuality = q;
                }
            }

            if (best is not null)
            {
                return best;
            }
        }

        return _defaultCulture;
    }

    private bool TryMatchSupported(string? candidate, out CultureInfo culture)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > KernLocalizationValidation.MaxCultureNameLength)
        {
            culture = _defaultCulture;
            return false;
        }

        string trimmed = candidate.Trim();
        if (_supported.TryGetValue(trimmed, out CultureInfo? exact))
        {
            culture = exact;
            return true;
        }

        int dash = trimmed.IndexOf('-', StringComparison.Ordinal);
        if (dash > 0 && _supported.TryGetValue(trimmed[..dash], out CultureInfo? parent))
        {
            culture = parent;
            return true;
        }

        culture = _defaultCulture;
        return false;
    }
}

public static class KernLocalizationExtensions
{
    public static IServiceCollection AddKernLocalization(
        this IServiceCollection services,
        Action<KernLocalizationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernLocalizationOptions options = new();
        configure?.Invoke(options);
        KernLocalizationValidation.ValidateOptions(options);

        services.Replace(ServiceDescriptor.Singleton(options));
        services.Replace(ServiceDescriptor.Singleton<IKernLocalizer>(sp =>
            new KernLocalizer(sp.GetRequiredService<KernLocalizationOptions>())));
        return services;
    }
}

/// <summary>
/// Installs fail-closed culture resolution and lock-free JSON/inline message catalog localization
/// (<see cref="IKernLocalizer"/> and <see cref="KernLocalizationMiddleware"/>).
/// </summary>
public sealed class KernLocalizationPackage : IKernPackage
{
    private readonly Action<KernLocalizationOptions>? _configure;

    public KernLocalizationPackage(Action<KernLocalizationOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernLocalizationOptions options = new();
            _configure?.Invoke(options);
            KernLocalizationValidation.ValidateOptions(options);
        });

        app.ConfigureServices(services => services.AddKernLocalization(_configure));
        app.ConfigureMiddleware(static webApp => webApp.UseMiddleware<KernLocalizationMiddleware>());
    }
}
