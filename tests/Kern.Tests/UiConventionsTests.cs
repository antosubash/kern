using System.Globalization;
using System.Security.Claims;
using Kern.Core.UI;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class UiConventionsTests
{
    [Fact]
    public void Conventions_DefineExpectedRule16BreakpointsAndTargets()
    {
        Assert.Equal(360, KernUiConventions.PhoneBreakpointPx);
        Assert.Equal(640, KernUiConventions.TabletBreakpointPx);
        Assert.Equal(1024, KernUiConventions.DesktopBreakpointPx);
        Assert.Equal(44, KernUiConventions.MinTouchTargetPx);
        Assert.Equal(48, KernUiConventions.RecommendedTouchTargetPx);
        Assert.Equal("/vendor/kern-ui/kern-ui.css", KernUiConventions.StylesheetPath);
        Assert.Equal(StatusCodes.Status409Conflict, KernUiConventions.ConflictStatusCode);
    }

    [Fact]
    public void ResolveTimeZone_PrecedenceIsClaimThenCookieThenHeader()
    {
        DefaultHttpContext httpContext = new();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(KernUiConventions.TimeZoneClaimType, "Europe/Vienna")],
            authenticationType: "Test"));
        httpContext.Request.Headers.Cookie = $"{KernUiConventions.TimeZoneCookieName}=America/New_York";
        httpContext.Request.Headers[KernUiConventions.TimeZoneHeaderName] = "Asia/Tokyo";

        TimeZoneInfo fromClaim = KernUiContext.FromHttpContext(httpContext).TimeZone;
        Assert.Equal("Europe/Vienna", fromClaim.Id);

        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        TimeZoneInfo fromCookie = KernUiContext.FromHttpContext(httpContext).TimeZone;
        Assert.Equal("America/New_York", fromCookie.Id);

        httpContext.Request.Headers.Remove("Cookie");
        TimeZoneInfo fromHeader = KernUiContext.FromHttpContext(httpContext).TimeZone;
        Assert.Equal("Asia/Tokyo", fromHeader.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Not/A_Real_Zone")]
    [InlineData("Europe/Vienna\r\nInjected: bad")]
    [InlineData("UTC with spaces")]
    public void ResolveTimeZone_FallsBackSafelyToUtcOnInvalidValues(string invalidZone)
    {
        DefaultHttpContext httpContext = new();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(KernUiConventions.TimeZoneClaimType, invalidZone)],
            authenticationType: "Test"));
        httpContext.Request.Headers.Cookie = $"{KernUiConventions.TimeZoneCookieName}={invalidZone}";
        httpContext.Request.Headers[KernUiConventions.TimeZoneHeaderName] = invalidZone;

        KernUiContext context = KernUiContext.FromHttpContext(httpContext);
        Assert.Equal(TimeZoneInfo.Utc.Id, context.TimeZone.Id);
    }

    [Fact]
    public void ResolveTimeZone_RejectsOversizedIdentifier()
    {
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers[KernUiConventions.TimeZoneHeaderName] =
            new string('A', KernUiConventions.MaxTimeZoneIdLength + 1);

        Assert.Equal(TimeZoneInfo.Utc.Id, KernUiContext.FromHttpContext(httpContext).TimeZone.Id);
    }

    [Fact]
    public void ResolveTimeZone_RejectsAmbiguousMultipleHeaders()
    {
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Append(KernUiConventions.TimeZoneHeaderName, "Europe/Vienna");
        httpContext.Request.Headers.Append(KernUiConventions.TimeZoneHeaderName, "Asia/Tokyo");

        Assert.Equal(TimeZoneInfo.Utc.Id, KernUiContext.FromHttpContext(httpContext).TimeZone.Id);
    }

    [Fact]
    public void FormatTimestamp_AppliesTimeZoneAndCulture()
    {
        TimeZoneInfo vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");
        KernUiContext context = new(CultureInfo.GetCultureInfo("de-AT"), vienna);
        DateTimeOffset utc = new(2026, 7, 15, 10, 30, 0, TimeSpan.Zero);

        string formatted = context.FormatTimestamp(utc);
        string withZone = context.FormatTimestampWithZone(utc);

        Assert.Equal("2026-07-15 12:30", formatted);
        Assert.Equal("2026-07-15 12:30 Europe/Vienna", withZone);
    }

    [Fact]
    public void HtmlLang_MapsInvariantCultureToEnglishAndPreservesRegionalLanguages()
    {
        KernUiContext invariant = new(CultureInfo.InvariantCulture, TimeZoneInfo.Utc);
        KernUiContext germanAustria = new(CultureInfo.GetCultureInfo("de-AT"), TimeZoneInfo.Utc);
        KernUiContext englishUs = new(CultureInfo.GetCultureInfo("en-US"), TimeZoneInfo.Utc);

        Assert.Equal("en", invariant.HtmlLang);
        Assert.Equal("de", germanAustria.HtmlLang);
        Assert.Equal("en", englishUs.HtmlLang);
    }

    [Fact]
    public void KernUiContextAccessor_IsScopedAndCachesPerRequest()
    {
        ServiceCollection services = new();
        services.AddKernUi();
        using ServiceProvider provider = services.BuildServiceProvider();

        using IServiceScope scope1 = provider.CreateScope();
        using IServiceScope scope2 = provider.CreateScope();

        IHttpContextAccessor accessor1 = scope1.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        DefaultHttpContext ctx1 = new();
        ctx1.Request.Headers[KernUiConventions.TimeZoneHeaderName] = "Europe/Vienna";
        accessor1.HttpContext = ctx1;

        KernUiContext resolved1a = scope1.ServiceProvider.GetRequiredService<KernUiContext>();
        KernUiContext resolved1b = scope1.ServiceProvider.GetRequiredService<IKernUiContextAccessor>().Current;
        Assert.Same(resolved1a, resolved1b);
        Assert.Equal("Europe/Vienna", resolved1a.TimeZone.Id);

        IHttpContextAccessor accessor2 = scope2.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor2.HttpContext = new DefaultHttpContext();
        KernUiContext resolved2 = scope2.ServiceProvider.GetRequiredService<KernUiContext>();
        Assert.Equal(TimeZoneInfo.Utc.Id, resolved2.TimeZone.Id);
    }

    [Fact]
    public void KernConflictProblem_ReturnsStandard409ProblemDetails()
    {
        ProblemHttpResult result = KernConflictProblem.Create(
            detail: "Task was modified by another user.",
            title: "Edit conflict",
            instance: "/api/tasks/42",
            resource: "task",
            expectedVersion: 3,
            actualVersion: 4);

        Assert.Equal(StatusCodes.Status409Conflict, result.StatusCode);
        Assert.Equal(KernUiConventions.ConflictErrorType, result.ProblemDetails.Type);
        Assert.Equal("Edit conflict", result.ProblemDetails.Title);
        Assert.Equal("Task was modified by another user.", result.ProblemDetails.Detail);
        Assert.Equal("/api/tasks/42", result.ProblemDetails.Instance);
        Assert.Equal("conflict", result.ProblemDetails.Extensions["code"]);
        Assert.Equal(true, result.ProblemDetails.Extensions["retryable"]);
        Assert.Equal("task", result.ProblemDetails.Extensions["resource"]);
        Assert.Equal(3L, result.ProblemDetails.Extensions["expectedVersion"]);
        Assert.Equal(4L, result.ProblemDetails.Extensions["actualVersion"]);
    }

    [Fact]
    public void KernUiAssets_ServesEmbeddedStylesheet()
    {
        Microsoft.Extensions.FileProviders.IFileProvider provider = KernUiExtensions.CreateAssetFileProvider();
        Microsoft.Extensions.FileProviders.IFileInfo file = provider.GetFileInfo("kern-ui.css");

        Assert.True(file.Exists);
        using Stream stream = file.CreateReadStream();
        using StreamReader reader = new(stream);
        string css = reader.ReadToEnd();

        Assert.Contains(KernUiTokens.Background, css, StringComparison.Ordinal);
        Assert.Contains(KernUiTokens.Focus, css, StringComparison.Ordinal);
        Assert.Contains("prefers-color-scheme: dark", css, StringComparison.Ordinal);
        Assert.Contains("overflow-x: auto", css, StringComparison.Ordinal);
    }
}
