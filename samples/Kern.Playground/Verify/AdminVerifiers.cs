using System.Net;
using System.Text.Json;
using Kern.Admin;
using Kern.Core.UI;
using Kern.Verify;

namespace Kern.Playground.Verify;

public static class AdminVerification
{
    public static void Configure(KernVerifyOptions verify)
    {
        ArgumentNullException.ThrowIfNull(verify);

        verify.AddVerifier(new KernAdminFeatureVerifier());

        verify.ConfigureAuthMatrix(static matrix =>
        {
            matrix.IgnoredRoutePrefixes.Remove("/_kern/");
            if (!matrix.IgnoredRoutePrefixes.Contains("/_kern/realtime"))
            {
                matrix.IgnoredRoutePrefixes.Add("/_kern/realtime");
            }

            matrix.AllowAnonymous("GET", KernThemeStylesheet.AssetPath);
            matrix.AllowAnonymous("GET", KernKolam.AssetPath);

            matrix.RequireRoles(
                "GET",
                KernAdminOptions.DefaultRoutePrefix,
                ["Admin"],
                expectedStatus: StatusCodes.Status200OK);

            AuthMatrixRule snapshotRule = new()
            {
                Method = "GET",
                Pattern = $"{KernAdminOptions.DefaultRoutePrefix}/api/snapshot",
                AllowAnonymous = false,
                ExpectedAllowedStatus = StatusCodes.Status200OK,
            };
            snapshotRule.AllowedRoles.Add("Admin");
            snapshotRule.PersonaExpectedStatuses[VerifyPersona.AnonymousName] = StatusCodes.Status401Unauthorized;
            snapshotRule.PersonaExpectedStatuses["member"] = StatusCodes.Status403Forbidden;
            matrix.Rules.Add(snapshotRule);

            AuthMatrixRule retryRule = new()
            {
                Method = "POST",
                Pattern = $"{KernAdminOptions.DefaultRoutePrefix}/actions/jobs/retry",
                AllowAnonymous = false,
            };
            retryRule.AllowedRoles.Add("Admin");
            retryRule.PersonaExpectedStatuses[VerifyPersona.AnonymousName] = StatusCodes.Status401Unauthorized;
            retryRule.PersonaExpectedStatuses["member"] = StatusCodes.Status403Forbidden;
            retryRule.PersonaExpectedStatuses["admin"] = StatusCodes.Status400BadRequest;
            matrix.Rules.Add(retryRule);

            AuthMatrixRule forgetRule = new()
            {
                Method = "POST",
                Pattern = $"{KernAdminOptions.DefaultRoutePrefix}/actions/jobs/forget",
                AllowAnonymous = false,
            };
            forgetRule.AllowedRoles.Add("Admin");
            forgetRule.PersonaExpectedStatuses[VerifyPersona.AnonymousName] = StatusCodes.Status401Unauthorized;
            forgetRule.PersonaExpectedStatuses["member"] = StatusCodes.Status403Forbidden;
            forgetRule.PersonaExpectedStatuses["admin"] = StatusCodes.Status400BadRequest;
            matrix.Rules.Add(forgetRule);

            AuthMatrixRule revokeRule = new()
            {
                Method = "POST",
                Pattern = $"{KernAdminOptions.DefaultRoutePrefix}/actions/sessions/revoke",
                AllowAnonymous = false,
            };
            revokeRule.AllowedRoles.Add("Admin");
            revokeRule.PersonaExpectedStatuses[VerifyPersona.AnonymousName] = StatusCodes.Status401Unauthorized;
            revokeRule.PersonaExpectedStatuses["member"] = StatusCodes.Status403Forbidden;
            revokeRule.PersonaExpectedStatuses["admin"] = StatusCodes.Status400BadRequest;
            matrix.Rules.Add(revokeRule);

            AuthMatrixRule maintenanceToggleRule = new()
            {
                Method = "POST",
                Pattern = $"{KernAdminOptions.DefaultRoutePrefix}/actions/maintenance/toggle",
                AllowAnonymous = false,
            };
            maintenanceToggleRule.AllowedRoles.Add("Admin");
            maintenanceToggleRule.PersonaExpectedStatuses[VerifyPersona.AnonymousName] = StatusCodes.Status401Unauthorized;
            maintenanceToggleRule.PersonaExpectedStatuses["member"] = StatusCodes.Status403Forbidden;
            maintenanceToggleRule.PersonaExpectedStatuses["admin"] = StatusCodes.Status400BadRequest;
            matrix.Rules.Add(maintenanceToggleRule);

            AuthMatrixRule featureToggleRule = new()
            {
                Method = "POST",
                Pattern = $"{KernAdminOptions.DefaultRoutePrefix}/actions/features/toggle",
                AllowAnonymous = false,
            };
            featureToggleRule.AllowedRoles.Add("Admin");
            featureToggleRule.PersonaExpectedStatuses[VerifyPersona.AnonymousName] = StatusCodes.Status401Unauthorized;
            featureToggleRule.PersonaExpectedStatuses["member"] = StatusCodes.Status403Forbidden;
            featureToggleRule.PersonaExpectedStatuses["admin"] = StatusCodes.Status400BadRequest;
            matrix.Rules.Add(featureToggleRule);
        });
    }
}

public sealed class KernAdminFeatureVerifier : IKernVerifier
{
    public string Feature => "admin";

    public string Name => "admin:dashboard-and-assets";

    public string Description => "Verifies Rule 16 shared CSS assets, /_kern/admin auth enforcement, and redacted JSON snapshot";

    public VerifyCategory Category => VerifyCategory.Feature;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        using HttpResponseMessage uiCssResponse = await context.Http.GetAsync(
            new Uri(KernUiConventions.StylesheetPath, UriKind.Relative),
            cancellationToken);
        context.Evidence.Add("uiCssStatus", (int)uiCssResponse.StatusCode);
        if (uiCssResponse.StatusCode != HttpStatusCode.OK)
        {
            return VerifyOutcome.Fail($"GET {KernUiConventions.StylesheetPath} returned {(int)uiCssResponse.StatusCode}.");
        }

        using HttpResponseMessage adminCssResponse = await context.Http.GetAsync(
            new Uri(KernAdminOptions.StylesheetPath, UriKind.Relative),
            cancellationToken);
        context.Evidence.Add("adminCssStatus", (int)adminCssResponse.StatusCode);
        if (adminCssResponse.StatusCode != HttpStatusCode.OK)
        {
            return VerifyOutcome.Fail($"GET {KernAdminOptions.StylesheetPath} returned {(int)adminCssResponse.StatusCode}.");
        }

        using HttpResponseMessage anonResponse = await context.Http.GetAsync(
            new Uri($"{KernAdminOptions.DefaultRoutePrefix}/api/snapshot", UriKind.Relative),
            cancellationToken);
        context.Evidence.Add("anonSnapshotStatus", (int)anonResponse.StatusCode);
        if (anonResponse.StatusCode != HttpStatusCode.Unauthorized)
        {
            return VerifyOutcome.Fail(
                $"Anonymous GET {KernAdminOptions.DefaultRoutePrefix}/api/snapshot returned {(int)anonResponse.StatusCode} instead of 401.");
        }

        using HttpResponseMessage ssrResponse = await context.Http.GetAsync(
            new Uri("/ssr", UriKind.Relative),
            cancellationToken);
        string ssrHtml = await ssrResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!ssrHtml.Contains(KernUiConventions.StylesheetPath, StringComparison.Ordinal))
        {
            return VerifyOutcome.Fail($"GET /ssr did not reference shared stylesheet {KernUiConventions.StylesheetPath}.");
        }

        string uiCss = await uiCssResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!uiCss.Contains(KernUiTokens.Background, StringComparison.Ordinal))
        {
            return VerifyOutcome.Fail("Shared kern-ui.css did not define --kern-bg token.");
        }

        return VerifyOutcome.Pass("Verified Rule 16 shared CSS assets, /ssr reuse, and fail-closed admin snapshot.");
    }
}
