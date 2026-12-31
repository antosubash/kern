using System.Text.RegularExpressions;
using Kern.Core.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Verify.Verifiers;

public sealed partial class SecurityHeadersVerifier : IKernVerifier
{
    public string Feature => "framework";

    public string Name => "framework:security-headers";

    public string Description => "Verifies HTTP security headers and unique per-request CSP nonces";

    public VerifyCategory Category => VerifyCategory.Framework;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        KernSecurityHeadersOptions? options = context.Services.GetService<KernSecurityHeadersOptions>();
        if (options is null)
        {
            return VerifyOutcome.Skip("KernSecurityPackage is not registered.");
        }

        string probePath = string.IsNullOrWhiteSpace(context.AppOptions.HealthPath)
            ? "/"
            : context.AppOptions.HealthPath;

        using HttpResponseMessage first = await context.Http.GetAsync(new Uri(probePath, UriKind.Relative), cancellationToken);
        using HttpResponseMessage second = await context.Http.GetAsync(new Uri(probePath, UriKind.Relative), cancellationToken);

        List<string> failures = [];

        if (options.EnableContentTypeOptions &&
            !HasHeaderValue(first, "X-Content-Type-Options", "nosniff"))
        {
            failures.Add("Missing or invalid X-Content-Type-Options: nosniff header.");
        }

        if (!string.IsNullOrEmpty(options.ReferrerPolicy) &&
            !HasHeaderValue(first, "Referrer-Policy", options.ReferrerPolicy))
        {
            failures.Add($"Missing or mismatched Referrer-Policy header (expected '{options.ReferrerPolicy}').");
        }

        if (!string.IsNullOrEmpty(options.FrameOptions) &&
            !HasHeaderValue(first, "X-Frame-Options", options.FrameOptions))
        {
            failures.Add($"Missing or mismatched X-Frame-Options header (expected '{options.FrameOptions}').");
        }

        if (!string.IsNullOrEmpty(options.PermissionsPolicy) &&
            !HasHeaderValue(first, "Permissions-Policy", options.PermissionsPolicy))
        {
            failures.Add("Missing or mismatched Permissions-Policy header.");
        }

        if (options.ContentSecurityPolicy.Enabled)
        {
            string cspHeader = options.ContentSecurityPolicy.ReportOnly
                ? KernSecurityHeadersMiddleware.ContentSecurityPolicyReportOnlyHeader
                : KernSecurityHeadersMiddleware.ContentSecurityPolicyHeader;

            string? cspFirst = GetHeaderValue(first, cspHeader);
            string? cspSecond = GetHeaderValue(second, cspHeader);

            if (string.IsNullOrWhiteSpace(cspFirst))
            {
                failures.Add($"Missing {cspHeader} header.");
            }
            else
            {
                if (!cspFirst.Contains("default-src", StringComparison.Ordinal))
                {
                    failures.Add($"{cspHeader} is missing a default-src directive.");
                }

                if (options.ContentSecurityPolicy.UseNonces)
                {
                    Match m1 = NonceRegex().Match(cspFirst);
                    Match m2 = string.IsNullOrWhiteSpace(cspSecond) ? Match.Empty : NonceRegex().Match(cspSecond);

                    if (!m1.Success || !m2.Success)
                    {
                        failures.Add($"{cspHeader} is missing a per-request 'nonce-...' token.");
                    }
                    else if (string.Equals(m1.Groups[1].Value, m2.Groups[1].Value, StringComparison.Ordinal))
                    {
                        failures.Add($"{cspHeader} reused the same CSP nonce across two consecutive requests.");
                    }
                }
            }
        }

        context.Evidence.Add("probePath", probePath);
        context.Evidence.Add("cspEnabled", options.ContentSecurityPolicy.Enabled);
        context.Evidence.Add("cspUseNonces", options.ContentSecurityPolicy.UseNonces);

        return failures.Count == 0
            ? VerifyOutcome.Pass($"Verified HTTP security headers and per-request CSP nonces on '{probePath}'.")
            : VerifyOutcome.Fail(string.Join(" ", failures));
    }

    private static bool HasHeaderValue(HttpResponseMessage response, string headerName, string expected) =>
        string.Equals(GetHeaderValue(response, headerName), expected, StringComparison.Ordinal);

    private static string? GetHeaderValue(HttpResponseMessage response, string headerName) =>
        response.Headers.TryGetValues(headerName, out IEnumerable<string>? values)
            ? values.FirstOrDefault()
            : null;

    [GeneratedRegex(@"'nonce-([A-Za-z0-9+/=]{16,})'", RegexOptions.CultureInvariant)]
    private static partial Regex NonceRegex();
}
