using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Kern.Tests;

public sealed class BlazorSsrTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public BlazorSsrTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task SsrPage_ReturnsSemanticHtmlWithZeroScripts()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/ssr", UriKind.Relative), cancellationToken);
        string html = await response.Content.ReadAsStringAsync(cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<!DOCTYPE html>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<html lang=\"en\">", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kern.css", html, StringComparison.Ordinal);
        Assert.Contains("<main", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<header", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<nav", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<footer", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"/\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/tasks\"", html, StringComparison.Ordinal);
        Assert.Contains("Review single-file wiring in Bootstrap/AppOptions.cs", html, StringComparison.Ordinal);
        Assert.Contains("Inspect Inertia v3 partial and deferred props", html, StringComparison.Ordinal);
        Assert.Contains("Verify zero-script Blazor SSR page at /ssr", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task KernStylesheet_IsServedWithDarkModeSupport()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(
            new Uri("/css/kern.css", UriKind.Relative),
            cancellationToken);
        string css = await response.Content.ReadAsStringAsync(cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/css", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("var(--kern-bg)", css, StringComparison.Ordinal);

        using HttpResponseMessage uiResponse = await client.GetAsync(
            new Uri("/vendor/kern-ui/kern-ui.css", UriKind.Relative),
            cancellationToken);
        string uiCss = await uiResponse.Content.ReadAsStringAsync(cancellationToken);

        Assert.Equal(HttpStatusCode.OK, uiResponse.StatusCode);
        Assert.Equal("text/css", uiResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("prefers-color-scheme: dark", uiCss, StringComparison.Ordinal);
    }
}
