using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kern.Core.UI;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Core.Maintenance;

/// <summary>
/// Enforces cluster-wide maintenance mode with a zero-allocation fast path when inactive,
/// always-on health/readiness probes, authorization-policy and secret-cookie bypasses,
/// and Rule 16 zero-JS HTML or RFC 7807 JSON 503 responses.
/// </summary>
public sealed class KernMaintenanceMiddleware
{
    private const string _bypassCookiePurpose = "Kern.Maintenance.Bypass.v1";

    private readonly RequestDelegate _next;
    private readonly IKernMaintenanceService _maintenance;
    private readonly KernMaintenanceOptions _options;
    private readonly IDataProtector _protector;
    private readonly PathString[] _excludedPaths;
    private readonly PathString _apiPrefix;

    public KernMaintenanceMiddleware(
        RequestDelegate next,
        IKernMaintenanceService maintenance,
        KernMaintenanceOptions options,
        IDataProtectionProvider dataProtectionProvider)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(maintenance);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);

        _next = next;
        _maintenance = maintenance;
        _options = options;
        _protector = dataProtectionProvider.CreateProtector(_bypassCookiePurpose);
        _apiPrefix = new PathString(options.ApiPrefix);
        _excludedPaths = BuildExcludedPaths(options);
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        ValueTask<MaintenanceState> stateTask = _maintenance.GetStateAsync(context.RequestAborted);
        if (stateTask.IsCompletedSuccessfully)
        {
            MaintenanceState state = stateTask.Result;
            if (!state.IsEnabled)
            {
                return _next(context);
            }

            return HandleActiveMaintenanceAsync(context, state);
        }

        return AwaitStateAndHandleAsync(context, stateTask);
    }

    private async Task AwaitStateAndHandleAsync(HttpContext context, ValueTask<MaintenanceState> stateTask)
    {
        MaintenanceState state = await stateTask;
        if (!state.IsEnabled)
        {
            await _next(context);
            return;
        }

        await HandleActiveMaintenanceAsync(context, state);
    }

    private async Task HandleActiveMaintenanceAsync(HttpContext context, MaintenanceState state)
    {
        if (IsExcludedPath(context.Request.Path))
        {
            await _next(context);
            return;
        }

        if (HasValidBypassSecretHeader(context, state))
        {
            IssueBypassCookie(context, state.BypassSecretHash!);
            await _next(context);
            return;
        }

        if (HasValidBypassCookie(context, state))
        {
            await _next(context);
            return;
        }

        if (await SatisfiesBypassPolicyAsync(context))
        {
            await _next(context);
            return;
        }

        await WriteServiceUnavailableAsync(context, state);
    }

    private bool IsExcludedPath(PathString path)
    {
        for (int i = 0; i < _excludedPaths.Length; i++)
        {
            if (path.StartsWithSegments(_excludedPaths[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasValidBypassSecretHeader(HttpContext context, MaintenanceState state)
    {
        if (string.IsNullOrEmpty(state.BypassSecretHash))
        {
            return false;
        }

        if (!context.Request.Headers.TryGetValue(_options.BypassHeaderName, out var values)
            || values.Count != 1)
        {
            return false;
        }

        string? candidate = values[0];
        return candidate is not null
            && KernMaintenanceValidation.VerifySecret(candidate, state.BypassSecretHash);
    }

    private void IssueBypassCookie(HttpContext context, string bypassSecretHash)
    {
        string protectedValue = _protector.Protect(bypassSecretHash);
        context.Response.Cookies.Append(
            _options.BypassCookieName,
            protectedValue,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
                IsEssential = true,
                Path = "/",
            });
    }

    private bool HasValidBypassCookie(HttpContext context, MaintenanceState state)
    {
        if (string.IsNullOrEmpty(state.BypassSecretHash))
        {
            return false;
        }

        if (!context.Request.Cookies.TryGetValue(_options.BypassCookieName, out string? rawCookie)
            || string.IsNullOrEmpty(rawCookie))
        {
            return false;
        }

        try
        {
            string unprotected = _protector.Unprotect(rawCookie);
            return KernMaintenanceValidation.ConstantTimeEqualsAscii(unprotected, state.BypassSecretHash);
        }
        catch (CryptographicException)
        {
            // Tampered or key-rotated bypass cookie — treat as unauthorized without logging the value (Rule 14).
            return false;
        }
    }

    private async Task<bool> SatisfiesBypassPolicyAsync(HttpContext context)
    {
        if (string.IsNullOrEmpty(_options.BypassAuthorizationPolicy)
            || context.User.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        IAuthorizationService? authorizationService = context.RequestServices.GetService<IAuthorizationService>();
        if (authorizationService is null)
        {
            return false;
        }

        AuthorizationResult result = await authorizationService.AuthorizeAsync(
            context.User,
            resource: null,
            policyName: _options.BypassAuthorizationPolicy);
        return result.Succeeded;
    }

    private async Task WriteServiceUnavailableAsync(HttpContext context, MaintenanceState state)
    {
        string message = string.IsNullOrWhiteSpace(state.Message)
            ? _options.DefaultMessage
            : state.Message;

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = state.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = "no-store";

        if (ShouldWriteJson(context.Request))
        {
            context.Response.ContentType = "application/problem+json; charset=utf-8";
            await using Utf8JsonWriter writer = new(context.Response.BodyWriter);
            writer.WriteStartObject();
            writer.WriteString("type", "https://kern.dev/problems/service-unavailable");
            writer.WriteString("title", "Service Unavailable");
            writer.WriteNumber("status", StatusCodes.Status503ServiceUnavailable);
            writer.WriteString("detail", message);
            writer.WriteNumber("retryAfterSeconds", state.RetryAfterSeconds);
            writer.WriteEndObject();
            await writer.FlushAsync(context.RequestAborted);
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        string encodedMessage = WebUtility.HtmlEncode(message);
        string retryLabel = state.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        string html = $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <title>Maintenance in Progress</title>
                <link rel="stylesheet" href="{KernUiConventions.StylesheetPath}" />
            </head>
            <body>
                <main class="kern-container kern-main">
                    <section class="kern-card" role="status" aria-live="polite">
                        <div class="kern-card-header">
                            <h1>Service temporarily unavailable</h1>
                            <span class="kern-badge kern-badge-warning">503 Maintenance</span>
                        </div>
                        <p>{encodedMessage}</p>
                        <p class="kern-muted">Please try again in {retryLabel} seconds.</p>
                    </section>
                </main>
            </body>
            </html>
            """;

        await context.Response.WriteAsync(html, Encoding.UTF8, context.RequestAborted);
    }

    private bool ShouldWriteJson(HttpRequest request)
    {
        if (request.Path.StartsWithSegments(_apiPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (request.Headers.TryGetValue("X-Inertia", out var inertiaValues)
            && string.Equals(inertiaValues.ToString(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string accept = request.Headers.Accept.ToString();
        if (accept.Length == 0)
        {
            return false;
        }

        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
            && !accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    private static PathString[] BuildExcludedPaths(KernMaintenanceOptions options)
    {
        List<PathString> paths = [new PathString(KernUiConventions.StylesheetPath)];

        if (!string.IsNullOrWhiteSpace(options.HealthPath))
        {
            paths.Add(new PathString(options.HealthPath));
        }

        if (!string.IsNullOrWhiteSpace(options.ReadinessPath))
        {
            paths.Add(new PathString(options.ReadinessPath));
        }

        foreach (string excluded in options.ExcludedPaths)
        {
            paths.Add(new PathString(excluded));
        }

        return [.. paths];
    }
}
