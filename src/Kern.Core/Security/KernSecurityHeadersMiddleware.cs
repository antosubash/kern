using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Kern.Core.Security;

/// <summary>
/// Middleware that generates per-request CSP nonces and applies fail-closed HTTP security headers.
/// Static header strings and CSP templates are pre-built once at construction time for minimal
/// per-request overhead (Rule 23).
/// </summary>
public sealed class KernSecurityHeadersMiddleware
{
    public const string ContentSecurityPolicyHeader = "Content-Security-Policy";
    public const string ContentSecurityPolicyReportOnlyHeader = "Content-Security-Policy-Report-Only";
    private const string _noncePlaceholder = "__KERN_CSP_NONCE__";

    private readonly RequestDelegate _next;
    private readonly KernSecurityHeadersOptions _options;
    private readonly bool _isDevelopment;
    private readonly string? _hstsHeaderValue;
    private readonly string? _cspHeaderName;
    private readonly string? _cspTemplate;
    private readonly bool _cspUsesNonce;

    public KernSecurityHeadersMiddleware(
        RequestDelegate next,
        KernSecurityHeadersOptions options,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);

        _next = next;
        _options = options;
        _isDevelopment = environment.IsDevelopment();

        if (options.EnableHstsInProduction && !_isDevelopment)
        {
            StringBuilder hsts = new();
            hsts.Append("max-age=").Append((long)options.HstsMaxAge.TotalSeconds);
            if (options.HstsIncludeSubDomains)
            {
                hsts.Append("; includeSubDomains");
            }

            if (options.HstsPreload)
            {
                hsts.Append("; preload");
            }

            _hstsHeaderValue = hsts.ToString();
        }

        if (options.ContentSecurityPolicy.Enabled)
        {
            _cspHeaderName = options.ContentSecurityPolicy.ReportOnly
                ? ContentSecurityPolicyReportOnlyHeader
                : ContentSecurityPolicyHeader;
            _cspUsesNonce = options.ContentSecurityPolicy.UseNonces;
            _cspTemplate = BuildCspTemplate(options.ContentSecurityPolicy, _isDevelopment);
        }
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        IHeaderDictionary headers = context.Response.Headers;

        if (_options.EnableContentTypeOptions && !headers.ContainsKey("X-Content-Type-Options"))
        {
            headers["X-Content-Type-Options"] = "nosniff";
        }

        if (!string.IsNullOrEmpty(_options.ReferrerPolicy) && !headers.ContainsKey("Referrer-Policy"))
        {
            headers["Referrer-Policy"] = _options.ReferrerPolicy;
        }

        if (!string.IsNullOrEmpty(_options.FrameOptions) && !headers.ContainsKey("X-Frame-Options"))
        {
            headers["X-Frame-Options"] = _options.FrameOptions;
        }

        if (!string.IsNullOrEmpty(_options.PermissionsPolicy) && !headers.ContainsKey("Permissions-Policy"))
        {
            headers["Permissions-Policy"] = _options.PermissionsPolicy;
        }

        if (_hstsHeaderValue is not null && context.Request.IsHttps && !headers.ContainsKey("Strict-Transport-Security"))
        {
            headers["Strict-Transport-Security"] = _hstsHeaderValue;
        }

        if (_cspHeaderName is not null && _cspTemplate is not null)
        {
            string cspValue;
            if (_cspUsesNonce)
            {
                string nonce = KernCspNonce.Generate();
                KernCspNonce.Set(context, nonce);
                cspValue = _cspTemplate.Replace(_noncePlaceholder, nonce, StringComparison.Ordinal);
            }
            else
            {
                cspValue = _cspTemplate;
            }

            if (!headers.ContainsKey(_cspHeaderName))
            {
                headers[_cspHeaderName] = cspValue;
            }
        }

        return _next(context);
    }

    internal static string BuildCspTemplate(KernCspOptions csp, bool isDevelopment)
    {
        List<string> directives = [];

        AppendDirective(directives, "default-src", csp.DefaultSrc, extra: null, appendNonce: false);
        AppendDirective(
            directives,
            "script-src",
            csp.ScriptSrc,
            isDevelopment ? csp.DevelopmentExtraScriptSrc : null,
            appendNonce: csp.UseNonces);
        AppendDirective(
            directives,
            "style-src",
            csp.StyleSrc,
            isDevelopment ? csp.DevelopmentExtraStyleSrc : null,
            appendNonce: csp.UseNonces);
        AppendDirective(directives, "img-src", csp.ImgSrc, extra: null, appendNonce: false);
        AppendDirective(directives, "font-src", csp.FontSrc, extra: null, appendNonce: false);
        AppendDirective(
            directives,
            "connect-src",
            csp.ConnectSrc,
            isDevelopment ? csp.DevelopmentExtraConnectSrc : null,
            appendNonce: false);
        AppendDirective(directives, "object-src", csp.ObjectSrc, extra: null, appendNonce: false);
        AppendDirective(directives, "base-uri", csp.BaseUri, extra: null, appendNonce: false);
        AppendDirective(directives, "form-action", csp.FormAction, extra: null, appendNonce: false);
        AppendDirective(directives, "frame-ancestors", csp.FrameAncestors, extra: null, appendNonce: false);

        if (!string.IsNullOrWhiteSpace(csp.ReportEndpoint))
        {
            directives.Add(string.Create(CultureInfo.InvariantCulture, $"report-uri {csp.ReportEndpoint}"));
        }

        return string.Join("; ", directives);
    }

    private static void AppendDirective(
        List<string> directives,
        string name,
        IList<string> sources,
        IList<string>? extra,
        bool appendNonce)
    {
        List<string> tokens = new(sources.Count + (extra?.Count ?? 0) + (appendNonce ? 1 : 0));
        foreach (string s in sources)
        {
            tokens.Add(s);
        }

        if (extra is not null)
        {
            foreach (string e in extra)
            {
                if (!tokens.Contains(e, StringComparer.Ordinal))
                {
                    tokens.Add(e);
                }
            }
        }

        if (appendNonce)
        {
            tokens.Add($"'nonce-{_noncePlaceholder}'");
        }

        if (tokens.Count > 0)
        {
            directives.Add($"{name} {string.Join(' ', tokens)}");
        }
    }
}
