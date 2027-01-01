using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Core.Routing;

/// <summary>
/// Endpoint metadata attached by <see cref="KernApiVersioningExtensions.MapApiVersion"/>.
/// Used by response filters (RFC 8594 headers) and OpenAPI multi-document filtering/deprecation.
/// </summary>
public sealed record KernApiVersionMetadata(
    string Version,
    bool IsDeprecated = false,
    DateTimeOffset? DeprecatedAt = null,
    DateTimeOffset? SunsetAt = null,
    string? SuccessorLink = null);

/// <summary>
/// Configuration for a versioned Minimal API route group.
/// </summary>
public sealed class KernApiVersionGroupOptions
{
    /// <summary>
    /// Marks all endpoints in this version group as deprecated (emits RFC 8594 <c>Deprecation</c> header
    /// and sets <c>deprecated: true</c> in OpenAPI 3.1 operations).
    /// </summary>
    public bool IsDeprecated { get; set; }

    /// <summary>
    /// Optional deprecation timestamp formatted as RFC 8594 <c>@&lt;unix-seconds&gt;</c>.
    /// Setting this automatically implies <see cref="IsDeprecated"/> is <see langword="true"/>.
    /// </summary>
    public DateTimeOffset? DeprecatedAt { get; set; }

    /// <summary>
    /// Optional planned sunset timestamp formatted as RFC 8594 IMF-fixdate (<c>Sunset</c> header).
    /// </summary>
    public DateTimeOffset? SunsetAt { get; set; }

    /// <summary>
    /// Optional successor version URI (relative <c>/api/v2</c> or absolute <c>https://...</c>)
    /// emitted as <c>Link: &lt;uri&gt;; rel="successor-version"</c>.
    /// </summary>
    public string? SuccessorLink { get; set; }
}

/// <summary>
/// Lightweight Minimal API versioned route groups with RFC 8594 <c>Deprecation</c> / <c>Sunset</c> headers.
/// </summary>
public static partial class KernApiVersioningExtensions
{
    public const string ApiVersionHeaderName = "API-Version";
    public const string DeprecationHeaderName = "Deprecation";
    public const string SunsetHeaderName = "Sunset";
    public const string LinkHeaderName = "Link";
    public const int MaxVersionLength = 32;
    public const int MaxSuccessorLinkLength = 512;

    [GeneratedRegex(@"^v[1-9][0-9]*(\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionTokenRegex();

    /// <summary>
    /// Maps a versioned Minimal API route group under <c>/{version}</c>, attaches
    /// <see cref="KernApiVersionMetadata"/>, and emits <c>API-Version</c> plus RFC 8594
    /// <c>Deprecation</c>/<c>Sunset</c>/<c>Link</c> headers when deprecated.
    /// </summary>
    public static RouteGroupBuilder MapApiVersion(
        this IEndpointRouteBuilder endpoints,
        string version,
        Action<KernApiVersionGroupOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        string normalizedVersion = ValidateAndNormalizeVersion(version);
        KernApiVersionGroupOptions options = new();
        configure?.Invoke(options);

        bool isDeprecated = options.IsDeprecated || options.DeprecatedAt.HasValue;
        string? normalizedSuccessor = ValidateSuccessorLink(options.SuccessorLink);

        if (options.SunsetAt.HasValue && !isDeprecated)
        {
            throw new ArgumentException(
                "ApiVersion.SunsetAt requires IsDeprecated = true or DeprecatedAt to be set.",
                nameof(configure));
        }

        if (options.DeprecatedAt.HasValue && options.SunsetAt.HasValue && options.SunsetAt.Value < options.DeprecatedAt.Value)
        {
            throw new ArgumentException(
                "ApiVersion.SunsetAt must not precede DeprecatedAt.",
                nameof(configure));
        }

        KernApiVersionMetadata metadata = new(
            normalizedVersion,
            isDeprecated,
            options.DeprecatedAt,
            options.SunsetAt,
            normalizedSuccessor);

        // Pre-format static StringValues once at startup for zero per-request allocation.
        Microsoft.Extensions.Primitives.StringValues versionHeader = new(normalizedVersion);
        Microsoft.Extensions.Primitives.StringValues deprecationHeader = isDeprecated
            ? new Microsoft.Extensions.Primitives.StringValues(
                options.DeprecatedAt.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"@{options.DeprecatedAt.Value.ToUnixTimeSeconds()}")
                    : "true")
            : Microsoft.Extensions.Primitives.StringValues.Empty;
        Microsoft.Extensions.Primitives.StringValues sunsetHeader = options.SunsetAt.HasValue
            ? new Microsoft.Extensions.Primitives.StringValues(
                options.SunsetAt.Value.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture))
            : Microsoft.Extensions.Primitives.StringValues.Empty;
        string? linkValue = normalizedSuccessor is not null
            ? $"<{normalizedSuccessor}>; rel=\"successor-version\""
            : null;

        RouteGroupBuilder group = endpoints.MapGroup($"/{normalizedVersion}");
        group.WithMetadata(metadata);
        group.AddEndpointFilter((filterContext, next) =>
        {
            HttpResponse response = filterContext.HttpContext.Response;
            response.Headers[ApiVersionHeaderName] = versionHeader;

            if (deprecationHeader.Count > 0)
            {
                response.Headers[DeprecationHeaderName] = deprecationHeader;
            }

            if (sunsetHeader.Count > 0)
            {
                response.Headers[SunsetHeaderName] = sunsetHeader;
            }

            if (linkValue is not null)
            {
                response.Headers.Append(LinkHeaderName, linkValue);
            }

            return next(filterContext);
        });

        return group;
    }

    public static bool IsValidVersionToken(string? version) =>
        !string.IsNullOrWhiteSpace(version)
        && version.Length <= MaxVersionLength
        && VersionTokenRegex().IsMatch(version.Trim());

    internal static string ValidateAndNormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new ArgumentException("API version must not be null, empty, or whitespace.", nameof(version));
        }

        string trimmed = version.Trim();
        if (!IsValidVersionToken(trimmed))
        {
            throw new ArgumentException(
                $"API version '{version}' is invalid. Expected format like 'v1', 'v2', or 'v1.1'.",
                nameof(version));
        }

        return trimmed;
    }

    private static string? ValidateSuccessorLink(string? successorLink)
    {
        if (successorLink is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(successorLink))
        {
            throw new ArgumentException("ApiVersion.SuccessorLink must not be blank when specified.", nameof(successorLink));
        }

        string trimmed = successorLink.Trim();
        if (trimmed.Length > MaxSuccessorLinkLength)
        {
            throw new ArgumentException($"ApiVersion.SuccessorLink must not exceed {MaxSuccessorLinkLength} characters.", nameof(successorLink));
        }

        if (trimmed.Any(static ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '<' or '>'))
        {
            throw new ArgumentException("ApiVersion.SuccessorLink must not contain whitespace, control characters, or angle brackets.", nameof(successorLink));
        }

        if (trimmed.StartsWith('/', StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return trimmed;
        }

        throw new ArgumentException(
            $"ApiVersion.SuccessorLink ('{successorLink}') must be a rooted relative path ('/api/v2') or an http/https URL.",
            nameof(successorLink));
    }
}
