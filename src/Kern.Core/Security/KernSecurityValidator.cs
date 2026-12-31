namespace Kern.Core.Security;

/// <summary>
/// Validates <see cref="KernSecurityHeadersOptions"/>, CSP directives, and CORS policies at startup,
/// collecting every problem into a single <see cref="KernStartupException"/> (Rules 10 &amp; 11).
/// </summary>
public static class KernSecurityValidator
{
    public static void Validate(KernSecurityHeadersOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        ValidateOptionalHeaderValue(options.ReferrerPolicy, nameof(options.ReferrerPolicy), errors);
        ValidateOptionalHeaderValue(options.PermissionsPolicy, nameof(options.PermissionsPolicy), errors);

        if (options.FrameOptions is not null)
        {
            if (!string.Equals(options.FrameOptions, "DENY", StringComparison.Ordinal) &&
                !string.Equals(options.FrameOptions, "SAMEORIGIN", StringComparison.Ordinal))
            {
                errors.Add("Security: FrameOptions must be 'DENY', 'SAMEORIGIN', or null.");
            }
        }

        if (options.EnableHstsInProduction &&
            (options.HstsMaxAge < TimeSpan.FromDays(1) || options.HstsMaxAge > TimeSpan.FromDays(730)))
        {
            errors.Add("Security: HstsMaxAge must be between 1 day and 730 days when EnableHstsInProduction is true.");
        }

        ValidateCsp(options.ContentSecurityPolicy, errors);
        KernCorsValidator.CollectErrors(options.CorsPolicies, options.DefaultCorsPolicyName, errors);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    private static void ValidateCsp(KernCspOptions csp, List<string> errors)
    {
        if (!csp.Enabled)
        {
            return;
        }

        ValidateDirectiveSources("default-src", csp.DefaultSrc, csp, errors);
        ValidateDirectiveSources("script-src", csp.ScriptSrc, csp, errors);
        ValidateDirectiveSources("style-src", csp.StyleSrc, csp, errors);
        ValidateDirectiveSources("img-src", csp.ImgSrc, csp, errors);
        ValidateDirectiveSources("font-src", csp.FontSrc, csp, errors);
        ValidateDirectiveSources("connect-src", csp.ConnectSrc, csp, errors);
        ValidateDirectiveSources("object-src", csp.ObjectSrc, csp, errors);
        ValidateDirectiveSources("base-uri", csp.BaseUri, csp, errors);
        ValidateDirectiveSources("form-action", csp.FormAction, csp, errors);
        ValidateDirectiveSources("frame-ancestors", csp.FrameAncestors, csp, errors);
        ValidateDirectiveSources("dev-script-src", csp.DevelopmentExtraScriptSrc, csp, errors);
        ValidateDirectiveSources("dev-style-src", csp.DevelopmentExtraStyleSrc, csp, errors);
        ValidateDirectiveSources("dev-connect-src", csp.DevelopmentExtraConnectSrc, csp, errors);

        if (csp.ReportEndpoint is not null)
        {
            if (string.IsNullOrWhiteSpace(csp.ReportEndpoint) || ContainsHeaderForbiddenChars(csp.ReportEndpoint))
            {
                errors.Add("Security: ContentSecurityPolicy.ReportEndpoint must be a valid relative path or HTTPS URI without control characters.");
            }
            else if (!csp.ReportEndpoint.StartsWith('/', StringComparison.Ordinal) &&
                     (!Uri.TryCreate(csp.ReportEndpoint, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add("Security: ContentSecurityPolicy.ReportEndpoint must be a relative path starting with '/' or an https:// URI.");
            }
        }
    }

    private static void ValidateDirectiveSources(
        string directiveName,
        IList<string> sources,
        KernCspOptions csp,
        List<string> errors)
    {
        for (int i = 0; i < sources.Count; i++)
        {
            string source = sources[i];
            if (string.IsNullOrWhiteSpace(source))
            {
                errors.Add($"Security: CSP directive '{directiveName}' contains a blank source at index {i}.");
                continue;
            }

            if (ContainsHeaderForbiddenChars(source) || source.Contains(';', StringComparison.Ordinal) || source.Any(char.IsWhiteSpace))
            {
                errors.Add($"Security: CSP directive '{directiveName}' contains invalid characters in source '{source}'.");
                continue;
            }

            if (string.Equals(source, "'unsafe-eval'", StringComparison.OrdinalIgnoreCase) && !csp.AllowUnsafeEval)
            {
                errors.Add($"Security: CSP directive '{directiveName}' includes 'unsafe-eval' without AllowUnsafeEval = true.");
            }

            if (string.Equals(source, "*", StringComparison.Ordinal) && !csp.AllowWildcardSources)
            {
                errors.Add($"Security: CSP directive '{directiveName}' includes wildcard '*' without AllowWildcardSources = true.");
            }
        }
    }

    private static void ValidateOptionalHeaderValue(string? value, string name, List<string> errors)
    {
        if (value is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(value) || ContainsHeaderForbiddenChars(value))
        {
            errors.Add($"Security: {name} must not be blank or contain control characters.");
        }
    }

    internal static bool ContainsHeaderForbiddenChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Strict startup validator for CORS policies (Rules 10, 11 &amp; 14).
/// </summary>
public static class KernCorsValidator
{
    public static void Validate(IList<KernCorsPolicyOptions> policies, string? defaultPolicyName = null)
    {
        ArgumentNullException.ThrowIfNull(policies);

        List<string> errors = [];
        CollectErrors(policies, defaultPolicyName, errors);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    internal static void CollectErrors(
        IList<KernCorsPolicyOptions> policies,
        string? defaultPolicyName,
        List<string> errors)
    {
        HashSet<string> seenNames = new(StringComparer.Ordinal);

        for (int i = 0; i < policies.Count; i++)
        {
            KernCorsPolicyOptions policy = policies[i];
            if (policy is null)
            {
                errors.Add($"CORS: Policy at index {i} must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(policy.Name) || KernSecurityValidator.ContainsHeaderForbiddenChars(policy.Name))
            {
                errors.Add($"CORS: Policy at index {i} must have a non-blank name without control characters.");
                continue;
            }

            if (!seenNames.Add(policy.Name))
            {
                errors.Add($"CORS: Duplicate policy name '{policy.Name}'.");
            }

            bool hasWildcardOrigin = policy.AllowAnyOrigin ||
                policy.AllowedOrigins.Any(static o => string.Equals(o, "*", StringComparison.Ordinal));

            if (hasWildcardOrigin && policy.AllowCredentials)
            {
                errors.Add($"CORS: Policy '{policy.Name}' cannot combine wildcard '*' origin with AllowCredentials = true.");
            }

            if (!policy.AllowAnyOrigin && policy.AllowedOrigins.Count == 0)
            {
                errors.Add($"CORS: Policy '{policy.Name}' must specify at least one origin or explicitly set AllowAnyOrigin = true.");
            }

            foreach (string origin in policy.AllowedOrigins)
            {
                if (string.Equals(origin, "*", StringComparison.Ordinal))
                {
                    if (!policy.AllowAnyOrigin)
                    {
                        errors.Add($"CORS: Policy '{policy.Name}' uses '*' in AllowedOrigins; set AllowAnyOrigin = true instead.");
                    }

                    continue;
                }

                if (!IsValidOrigin(origin))
                {
                    errors.Add($"CORS: Policy '{policy.Name}' has invalid origin '{origin}'. Origins must be http:// or https:// with no path, query, fragment, userinfo, or trailing slash.");
                }
            }

            if (policy.PreflightMaxAge.HasValue &&
                (policy.PreflightMaxAge.Value < TimeSpan.Zero || policy.PreflightMaxAge.Value > TimeSpan.FromDays(1)))
            {
                errors.Add($"CORS: Policy '{policy.Name}' PreflightMaxAge must be between 0 and 24 hours.");
            }

            ValidateTokenList(policy.Name, "AllowedMethods", policy.AllowedMethods, errors);
            ValidateTokenList(policy.Name, "AllowedHeaders", policy.AllowedHeaders, errors);
            ValidateTokenList(policy.Name, "ExposedHeaders", policy.ExposedHeaders, errors);
        }

        if (defaultPolicyName is not null)
        {
            if (string.IsNullOrWhiteSpace(defaultPolicyName))
            {
                errors.Add("CORS: DefaultCorsPolicyName must not be blank when provided.");
            }
            else if (!seenNames.Contains(defaultPolicyName))
            {
                errors.Add($"CORS: DefaultCorsPolicyName '{defaultPolicyName}' does not match any registered CORS policy.");
            }
        }
    }

    private static bool IsValidOrigin(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin) || origin.EndsWith('/', StringComparison.Ordinal))
        {
            return false;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static void ValidateTokenList(string policyName, string fieldName, IList<string> values, List<string> errors)
    {
        foreach (string value in values)
        {
            if (string.IsNullOrWhiteSpace(value) || KernSecurityValidator.ContainsHeaderForbiddenChars(value))
            {
                errors.Add($"CORS: Policy '{policyName}' contains an invalid value in {fieldName}.");
            }
        }
    }
}
