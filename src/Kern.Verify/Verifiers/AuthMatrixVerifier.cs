using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Verify.Verifiers;

/// <summary>
/// Verifies fail-closed endpoint authorization coverage, ASP.NET Core auth metadata consistency,
/// and the full Persona/Role x Endpoint runtime access matrix.
/// </summary>
public sealed class AuthMatrixVerifier : IKernVerifier
{
    private const string _inertiaHeader = "X-Inertia";
    private const string _inertiaLocationHeader = "X-Inertia-Location";

    public string Feature => "auth";

    public string Name => "framework:auth-matrix";

    public string Description => "Verifies endpoint authentication, role/policy access matrix, and fail-closed route coverage";

    public VerifyCategory Category => VerifyCategory.AuthMatrix;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        KernAuthMatrixOptions matrix = context.VerifyOptions.AuthMatrix;
        if (!matrix.Enabled)
        {
            return VerifyOutcome.Skip("AuthMatrix verification is not enabled.");
        }

        IEnumerable<EndpointDataSource> dataSources = context.App is IEndpointRouteBuilder routeBuilder
            ? routeBuilder.DataSources
            : context.Services.GetServices<EndpointDataSource>();

        IReadOnlyDictionary<string, DiscoveredEndpoint> endpoints = DiscoverEndpoints(
            dataSources,
            context.AppOptions.HealthPath,
            context.AppOptions.ReadinessPath,
            matrix.IgnoredRoutePrefixes);

        List<VerifyAuthMatrixCellResult> cells = [];
        HashSet<string> coveredKeys = new(StringComparer.OrdinalIgnoreCase);

        // 1. Validate declared rules exist and match ASP.NET Core endpoint metadata.
        foreach (AuthMatrixRule rule in matrix.Rules)
        {
            string key = BuildEndpointKey(rule.Method, rule.Pattern);
            coveredKeys.Add(key);

            if (!endpoints.TryGetValue(key, out DiscoveredEndpoint? endpoint))
            {
                cells.Add(new VerifyAuthMatrixCellResult(
                    rule.Method,
                    rule.Pattern,
                    rule.SamplePath ?? rule.Pattern,
                    "metadata",
                    "registered endpoint",
                    null,
                    false,
                    $"Endpoint '{key}' is declared in AuthMatrix but not registered in EndpointDataSource."));
                continue;
            }

            VerifyAuthMatrixCellResult? metadataFailure = ValidateMetadata(rule, endpoint);
            if (metadataFailure is not null)
            {
                cells.Add(metadataFailure);
            }
        }

        // 2. Fail-closed coverage check: every non-ignored route must be declared in the matrix.
        if (matrix.RequireCompleteCoverage)
        {
            foreach ((string key, DiscoveredEndpoint endpoint) in endpoints.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!coveredKeys.Contains(key))
                {
                    string metadataSummary = endpoint.HasAllowAnonymous
                        ? "AllowAnonymous"
                        : endpoint.HasAuthorize
                            ? "Authorize"
                            : "NONE (unprotected)";

                    cells.Add(new VerifyAuthMatrixCellResult(
                        endpoint.Method,
                        endpoint.Pattern,
                        endpoint.Pattern,
                        "coverage",
                        "declared in AuthMatrix",
                        null,
                        false,
                        $"Unclassified endpoint '{key}' (metadata: {metadataSummary}) is missing from AuthMatrix rules."));
                }
            }
        }

        // 3. Execute Persona x Endpoint runtime matrix.
        List<VerifyPersona> personas = BuildEffectivePersonas(matrix);
        AuthMatrixSessionMinter minter = new(matrix);

        foreach (AuthMatrixRule rule in matrix.Rules)
        {
            string key = BuildEndpointKey(rule.Method, rule.Pattern);
            if (!endpoints.ContainsKey(key))
            {
                continue;
            }

            string requestPath = string.IsNullOrWhiteSpace(rule.SamplePath) ? rule.Pattern : rule.SamplePath;

            foreach (VerifyPersona persona in personas)
            {
                VerifyAuthMatrixCellResult cell = await EvaluateCellAsync(
                    context,
                    matrix,
                    minter,
                    rule,
                    requestPath,
                    persona,
                    cancellationToken);

                cells.Add(cell);
            }
        }

        // 4. Execute fail-closed Persona x Resource x Action policy matrix.
        List<VerifyAuthMatrixCellResult> resourceCells =
            await ResourceAuthMatrixEvaluator.EvaluateAsync(context, matrix, personas, cancellationToken);
        cells.AddRange(resourceCells);

        int failedCount = cells.Count(static cell => !cell.Passed);
        int passedCount = cells.Count - failedCount;

        context.Evidence
            .Add("discoveredEndpoints", endpoints.Count)
            .Add("matrixRules", matrix.Rules.Count)
            .Add("resourceRules", matrix.ResourceRules.Count)
            .Add("personas", string.Join(", ", personas.Select(static p => p.Name)))
            .Add("cellsEvaluated", cells.Count)
            .Add("cellsFailed", failedCount);

        if (failedCount > 0)
        {
            string summary = $"{failedCount} of {cells.Count} auth matrix check(s) failed ({passedCount} passed).";
            return VerifyOutcome.Fail(summary, matrixCells: cells);
        }

        return VerifyOutcome.Pass(
            $"All {cells.Count} auth matrix check(s) passed across {endpoints.Count} endpoint(s) and {personas.Count} persona(s).",
            matrixCells: cells);
    }

    private static VerifyAuthMatrixCellResult? ValidateMetadata(AuthMatrixRule rule, DiscoveredEndpoint endpoint)
    {
        if (rule.AllowAnonymous)
        {
            if (endpoint.HasAuthorize && !endpoint.HasAllowAnonymous)
            {
                return new VerifyAuthMatrixCellResult(
                    rule.Method,
                    rule.Pattern,
                    rule.SamplePath ?? rule.Pattern,
                    "metadata",
                    "AllowAnonymous / public",
                    null,
                    false,
                    "Rule declares AllowAnonymous, but endpoint has [Authorize]/RequireAuthorization() without AllowAnonymous.");
            }

            return null;
        }

        if (endpoint.HasAllowAnonymous)
        {
            return new VerifyAuthMatrixCellResult(
                rule.Method,
                rule.Pattern,
                rule.SamplePath ?? rule.Pattern,
                "metadata",
                "RequireAuthorization",
                null,
                false,
                "Rule requires authentication, but endpoint is marked AllowAnonymous.");
        }

        if (!endpoint.HasAuthorize)
        {
            return new VerifyAuthMatrixCellResult(
                rule.Method,
                rule.Pattern,
                rule.SamplePath ?? rule.Pattern,
                "metadata",
                "RequireAuthorization",
                null,
                false,
                "Rule requires authentication, but endpoint has no [Authorize]/RequireAuthorization() metadata.");
        }

        return null;
    }

    private static async Task<VerifyAuthMatrixCellResult> EvaluateCellAsync(
        KernVerifyContext context,
        KernAuthMatrixOptions matrix,
        AuthMatrixSessionMinter minter,
        AuthMatrixRule rule,
        string requestPath,
        VerifyPersona persona,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(new HttpMethod(rule.Method), requestPath);
        if (rule.ExpectInertia)
        {
            request.Headers.TryAddWithoutValidation(_inertiaHeader, "true");
        }

        if (rule.RequestBody is not null)
        {
            request.Content = new StringContent(rule.RequestBody, Encoding.UTF8, rule.ContentType);
        }

        await minter.ApplyAuthenticationAsync(context.Services, persona, request, cancellationToken);

        HttpResponseMessage response;
        try
        {
            response = await context.Http.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Isolate per-cell route exceptions into failed matrix cells so remaining endpoints still verify.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            int? inferredStatus = ex is HttpRequestException ? null : StatusCodes.Status500InternalServerError;
            return new VerifyAuthMatrixCellResult(
                rule.Method,
                rule.Pattern,
                requestPath,
                persona.Name,
                DetermineExpectedLabel(matrix, rule, requestPath, persona),
                inferredStatus,
                false,
                $"Request threw {ex.GetType().Name}: {VerifySecretRedactor.RedactText(ex.Message)}");
        }

        using (response)
        {
            int statusCode = (int)response.StatusCode;

            if (rule.PersonaExpectedStatuses.TryGetValue(persona.Name, out int explicitStatus))
            {
                bool matches = statusCode == explicitStatus;
                return new VerifyAuthMatrixCellResult(
                    rule.Method,
                    rule.Pattern,
                    requestPath,
                    persona.Name,
                    $"HTTP {explicitStatus}",
                    statusCode,
                    matches,
                    matches
                        ? $"Returned expected HTTP {statusCode}."
                        : $"Expected HTTP {explicitStatus}, got HTTP {statusCode}.");
            }

            ExpectedAccess access = DetermineExpectedAccess(rule, persona);
            return EvaluateStatus(matrix, rule, requestPath, persona, access, response, statusCode);
        }
    }

    private static string DetermineExpectedLabel(
        KernAuthMatrixOptions matrix,
        AuthMatrixRule rule,
        string requestPath,
        VerifyPersona persona)
    {
        if (rule.PersonaExpectedStatuses.TryGetValue(persona.Name, out int explicitStatus))
        {
            return $"HTTP {explicitStatus}";
        }

        ExpectedAccess access = DetermineExpectedAccess(rule, persona);
        bool isApi = IsApiPath(requestPath, matrix.ApiPrefix);
        return access switch
        {
            ExpectedAccess.Unauthenticated when rule.ExpectInertia => $"409 + {_inertiaLocationHeader}",
            ExpectedAccess.Unauthenticated when isApi => "401 Unauthorized",
            ExpectedAccess.Unauthenticated => $"302 -> {matrix.LoginPath}",
            ExpectedAccess.Forbidden => isApi || rule.ExpectInertia ? "403 Forbidden" : "403 or 302 AccessDenied",
            _ => rule.ExpectedAllowedStatus.HasValue ? $"HTTP {rule.ExpectedAllowedStatus.Value}" : "2xx/3xx (allowed)",
        };
    }

    private static ExpectedAccess DetermineExpectedAccess(AuthMatrixRule rule, VerifyPersona persona)
    {
        if (rule.AllowAnonymous)
        {
            return ExpectedAccess.Allow;
        }

        if (persona.IsAnonymous)
        {
            return ExpectedAccess.Unauthenticated;
        }

        bool hasRoleRestriction = rule.AllowedRoles.Count > 0;
        bool hasPersonaRestriction = rule.AllowedPersonas.Count > 0;

        if (!hasRoleRestriction && !hasPersonaRestriction)
        {
            return ExpectedAccess.Allow;
        }

        bool personaAllowed = hasPersonaRestriction
            && rule.AllowedPersonas.Any(allowed => string.Equals(allowed, persona.Name, StringComparison.OrdinalIgnoreCase));

        bool roleAllowed = hasRoleRestriction
            && rule.AllowedRoles.Any(requiredRole =>
                persona.Roles.Any(personaRole => string.Equals(personaRole, requiredRole, StringComparison.OrdinalIgnoreCase)));

        return personaAllowed || roleAllowed
            ? ExpectedAccess.Allow
            : ExpectedAccess.Forbidden;
    }

    private static VerifyAuthMatrixCellResult EvaluateStatus(
        KernAuthMatrixOptions matrix,
        AuthMatrixRule rule,
        string requestPath,
        VerifyPersona persona,
        ExpectedAccess access,
        HttpResponseMessage response,
        int statusCode)
    {
        bool isApi = IsApiPath(requestPath, matrix.ApiPrefix);

        switch (access)
        {
            case ExpectedAccess.Unauthenticated:
                {
                    if (rule.ExpectInertia)
                    {
                        bool hasLocation = response.Headers.TryGetValues(_inertiaLocationHeader, out IEnumerable<string>? values)
                            && values.Any(value => value.StartsWith(matrix.LoginPath, StringComparison.OrdinalIgnoreCase));
                        bool ok = statusCode == StatusCodes.Status409Conflict && hasLocation;
                        return new VerifyAuthMatrixCellResult(
                            rule.Method,
                            rule.Pattern,
                            requestPath,
                            persona.Name,
                            $"409 + {_inertiaLocationHeader}",
                            statusCode,
                            ok,
                            ok
                                ? "Unauthenticated Inertia request returned 409 with X-Inertia-Location."
                                : $"Expected 409 with {_inertiaLocationHeader} starting with '{matrix.LoginPath}', got HTTP {statusCode}.");
                    }

                    if (isApi)
                    {
                        bool ok = statusCode == StatusCodes.Status401Unauthorized;
                        return new VerifyAuthMatrixCellResult(
                            rule.Method,
                            rule.Pattern,
                            requestPath,
                            persona.Name,
                            "401 Unauthorized",
                            statusCode,
                            ok,
                            ok
                                ? "Unauthenticated API request returned 401."
                                : $"Expected 401 Unauthorized for anonymous API request, got HTTP {statusCode}.");
                    }

                    string? location = response.Headers.Location?.ToString();
                    bool redirectsToLogin = statusCode is StatusCodes.Status302Found or StatusCodes.Status303SeeOther
                        && location is not null
                        && location.Contains(matrix.LoginPath, StringComparison.OrdinalIgnoreCase);

                    return new VerifyAuthMatrixCellResult(
                        rule.Method,
                        rule.Pattern,
                        requestPath,
                        persona.Name,
                        $"302 -> {matrix.LoginPath}",
                        statusCode,
                        redirectsToLogin,
                        redirectsToLogin
                            ? $"Unauthenticated web request redirected to '{location}'."
                            : $"Expected redirect to '{matrix.LoginPath}', got HTTP {statusCode} (Location: '{location ?? "(none)"}').");
                }

            case ExpectedAccess.Forbidden:
                {
                    bool ok = isApi || rule.ExpectInertia
                        ? statusCode == StatusCodes.Status403Forbidden
                        : statusCode is StatusCodes.Status403Forbidden or StatusCodes.Status302Found;

                    string expectedLabel = isApi || rule.ExpectInertia ? "403 Forbidden" : "403 or 302 AccessDenied";
                    return new VerifyAuthMatrixCellResult(
                        rule.Method,
                        rule.Pattern,
                        requestPath,
                        persona.Name,
                        expectedLabel,
                        statusCode,
                        ok,
                        ok
                            ? $"Unauthorized persona '{persona.Name}' was blocked with HTTP {statusCode}."
                            : $"Expected {expectedLabel} for persona '{persona.Name}', got HTTP {statusCode}.");
                }

            default:
                {
                    if (rule.ExpectedAllowedStatus.HasValue)
                    {
                        int expected = rule.ExpectedAllowedStatus.Value;
                        bool ok = statusCode == expected;
                        return new VerifyAuthMatrixCellResult(
                            rule.Method,
                            rule.Pattern,
                            requestPath,
                            persona.Name,
                            $"HTTP {expected}",
                            statusCode,
                            ok,
                            ok
                                ? $"Allowed persona '{persona.Name}' received HTTP {statusCode}."
                                : $"Expected HTTP {expected} for allowed persona '{persona.Name}', got HTTP {statusCode}.");
                    }

                    bool allowedOk = statusCode is (>= 200 and <= 299) or (>= 301 and <= 308);
                    return new VerifyAuthMatrixCellResult(
                        rule.Method,
                        rule.Pattern,
                        requestPath,
                        persona.Name,
                        "2xx/3xx (allowed)",
                        statusCode,
                        allowedOk,
                        allowedOk
                            ? $"Allowed persona '{persona.Name}' succeeded with HTTP {statusCode}."
                            : $"Allowed persona '{persona.Name}' failed with HTTP {statusCode} (expected 2xx/3xx).");
                }
        }
    }

    private static List<VerifyPersona> BuildEffectivePersonas(KernAuthMatrixOptions matrix)
    {
        List<VerifyPersona> personas = [];
        bool hasAnonymous = matrix.Personas.Any(static p => p.IsAnonymous);

        if (!hasAnonymous)
        {
            personas.Add(new VerifyPersona
            {
                Name = VerifyPersona.AnonymousName,
                IsAnonymous = true,
            });
        }

        personas.AddRange(matrix.Personas);
        return personas;
    }

    private static Dictionary<string, DiscoveredEndpoint> DiscoverEndpoints(
        IEnumerable<EndpointDataSource> dataSources,
        string? healthPath,
        string? readinessPath,
        IList<string> ignoredPrefixes)
    {
        Dictionary<string, DiscoveredEndpoint> result = new(StringComparer.OrdinalIgnoreCase);

        foreach (EndpointDataSource source in dataSources)
        {
            foreach (Endpoint endpoint in source.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                {
                    continue;
                }

                string rawPattern = routeEndpoint.RoutePattern.RawText ?? string.Empty;
                string pattern = rawPattern.Length == 0 ? "/" : rawPattern;
                if (!pattern.StartsWith('/', StringComparison.Ordinal))
                {
                    pattern = "/" + pattern;
                }

                if (ShouldIgnoreEndpoint(routeEndpoint, pattern, healthPath, readinessPath, ignoredPrefixes))
                {
                    continue;
                }

                bool hasAllowAnonymous = routeEndpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
                bool hasAuthorize = routeEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Count > 0;

                HttpMethodMetadata? methodMetadata = routeEndpoint.Metadata.GetMetadata<HttpMethodMetadata>();
                IEnumerable<string> methods = methodMetadata is { HttpMethods.Count: > 0 }
                    ? methodMetadata.HttpMethods.Select(static m => m.ToUpperInvariant())
                    : ["GET"];

                foreach (string method in methods)
                {
                    string key = BuildEndpointKey(method, pattern);
                    result[key] = new DiscoveredEndpoint(method, pattern, hasAuthorize, hasAllowAnonymous);
                }
            }
        }

        return result;
    }

    private static bool ShouldIgnoreEndpoint(
        RouteEndpoint endpoint,
        string pattern,
        string? healthPath,
        string? readinessPath,
        IList<string> ignoredPrefixes)
    {
        if ((!string.IsNullOrWhiteSpace(healthPath) && string.Equals(pattern, healthPath, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(readinessPath) && string.Equals(pattern, readinessPath, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        foreach (string prefix in ignoredPrefixes)
        {
            if (!string.IsNullOrWhiteSpace(prefix)
                && pattern.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (RoutesFrameworkVerifier.IsStaticAssetEndpoint(endpoint))
        {
            return true;
        }

        if (endpoint.DisplayName is not null
            && endpoint.DisplayName.Contains("Health checks", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsApiPath(string path, string apiPrefix)
    {
        if (string.Equals(apiPrefix, "/", StringComparison.Ordinal))
        {
            return true;
        }

        string normalized = apiPrefix.TrimEnd('/');
        if (normalized.Length == 0)
        {
            return true;
        }

        return path.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(normalized + "?", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildEndpointKey(string method, string pattern) =>
        $"{method.Trim().ToUpperInvariant()} {pattern.Trim()}";

    private enum ExpectedAccess
    {
        Allow,
        Unauthenticated,
        Forbidden,
    }

    private sealed record DiscoveredEndpoint(
        string Method,
        string Pattern,
        bool HasAuthorize,
        bool HasAllowAnonymous);
}
