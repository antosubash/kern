using System.Net;
using Kern.Core.UI;
using Kern.Verify;

namespace Kern.Playground.Verify;

public static class UiConventionsVerification
{
    public static void Configure(KernVerifyOptions verify)
    {
        ArgumentNullException.ThrowIfNull(verify);
        verify.AddVerifier(new KernUiConventionsVerifier());
    }
}

public sealed class KernUiConventionsVerifier : IKernVerifier
{
    public string Feature => "ui";

    public string Name => "ui:shared-css-and-ssr";

    public string Description => "Verifies Rule 16 shared CSS assets and /ssr reuse";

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

        return VerifyOutcome.Pass("Verified Rule 16 shared CSS assets and /ssr reuse.");
    }
}
