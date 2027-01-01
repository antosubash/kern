using System.Net;
using Kern.Core;
using Kern.Core.UI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class BrandAndThemeTests
{
    [Fact]
    public void DefaultTokensPassWcagAAContrastInLightAndDark()
    {
        IReadOnlyList<string> problems = KernContrast.FindProblems(KernThemeTokens.Default);
        Assert.Empty(problems);
    }

    [Fact]
    public void ContrastCheckerFlagsLowContrastPairs()
    {
        KernThemeTokens lowContrast = KernThemeTokens.Default with
        {
            Accent = KernColorValue.FromPair("#d0d0d0", "#222222"),
        };

        IReadOnlyList<string> problems = KernContrast.FindProblems(lowContrast);
        Assert.NotEmpty(problems);
        Assert.Contains(problems, static p => p.Contains("accent", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("red; body { display: none }")]
    [InlineData("url(https://evil.example/x.svg)")]
    [InlineData("expression(alert(1))")]
    [InlineData("rgb(1, 2, 3")]
    [InlineData("#fff\ncolor: red")]
    public void CssValidatorRejectsUnsafeColorValues(string unsafeColor)
    {
        Assert.Throws<ArgumentException>(() => KernBrandCssValidator.ValidateColor(unsafeColor, "accent"));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("//evil.example/logo.svg")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    public void CssValidatorRejectsUnsafeAssetPaths(string unsafePath)
    {
        Assert.Throws<ArgumentException>(() => KernBrandCssValidator.ValidateOptionalAssetPath(unsafePath, "logo"));
    }

    [Fact]
    public void KolamIsDeterministicForAppName()
    {
        KernKolam first = KernKolam.ForName("Kern Playground");
        KernKolam second = KernKolam.ForName("Kern Playground");
        KernKolam other = KernKolam.ForName("Different App");

        Assert.Equal(first.Digest, second.Digest);
        Assert.Equal(first.Href, second.Href);
        Assert.NotEqual(first.Digest, other.Digest);
        Assert.Contains("<svg", KernKolam.SvgFor("Kern Playground"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThemeStylesheetKolamAndFrameAssetsAreServedWithExpectedHeaders()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernBrand brand = new() { Name = "Kern Test App" };
        KernOptions options = new()
        {
            AppName = "Kern Test App",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernUiPackage(brand));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        KernThemeStylesheet stylesheet = app.Services.GetRequiredService<KernThemeStylesheet>();
        KernKolam kolam = app.Services.GetRequiredService<KernKolam>();

        HttpResponseMessage themeResponse = await client.GetAsync(new Uri(stylesheet.Href, UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, themeResponse.StatusCode);
        Assert.Equal("text/css", themeResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("immutable", themeResponse.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.Ordinal);
        string css = await themeResponse.Content.ReadAsStringAsync(ct);
        Assert.Contains("--kern-accent: light-dark(", css, StringComparison.Ordinal);
        Assert.Contains("--kern-kolam: url(", css, StringComparison.Ordinal);

        HttpResponseMessage unversionedTheme = await client.GetAsync(new Uri(KernThemeStylesheet.AssetPath, UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, unversionedTheme.StatusCode);
        Assert.Contains("no-cache", unversionedTheme.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.Ordinal);

        HttpResponseMessage kolamResponse = await client.GetAsync(new Uri(kolam.Href, UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, kolamResponse.StatusCode);
        Assert.Equal("image/svg+xml", kolamResponse.Content.Headers.ContentType?.MediaType);

        HttpResponseMessage frameResponse = await client.GetAsync(new Uri(KernUiConventions.FrameStylesheetPath, UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, frameResponse.StatusCode);

        HttpResponseMessage partsResponse = await client.GetAsync(new Uri(KernUiConventions.PartsStylesheetPath, UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, partsResponse.StatusCode);
    }

    [Fact]
    public void ThemePreferenceResolvesValidCookieAndAddsVaryHeader()
    {
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Cookie = $"{KernThemePreference.CookieName}=dark";

        string resolved = KernThemePreference.Resolve(httpContext);
        Assert.Equal("dark", resolved);
        Assert.Contains("Cookie", httpContext.Response.Headers.Vary.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ThemePreferenceIgnoresInvalidCookieValues()
    {
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Cookie = $"{KernThemePreference.CookieName}=neon-invalid";

        string resolved = KernThemePreference.Resolve(httpContext);
        Assert.Equal(string.Empty, resolved);
    }
}
