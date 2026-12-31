using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core;
using Kern.Core.UI;
using Kern.Testing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class FlashMessagesTests
{
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Validation_CollectsAllOptionErrorsAndRejectsBadMessages()
    {
        KernFlashOptions badOptions = new()
        {
            CookieName = "bad;name",
            MaxMessages = 0,
            MaxMessageLength = 1000,
            MaxCookieBytes = 50,
            CookieLifetime = TimeSpan.Zero,
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernFlashValidation.ValidateOptions(badOptions));
        Assert.Equal(5, ex.Errors.Count);

        KernFlashOptions valid = new() { MaxMessageLength = 20 };
        Assert.Throws<ArgumentException>(() => KernFlashValidation.ValidateMessage("bogus", "ok", valid));
        Assert.Throws<ArgumentException>(() => KernFlashValidation.ValidateMessage(KernFlashLevel.Success, "   ", valid));
        Assert.Throws<ArgumentException>(() => KernFlashValidation.ValidateMessage(KernFlashLevel.Info, new string('x', 21), valid));
        Assert.Throws<ArgumentException>(() => KernFlashValidation.ValidateMessage(KernFlashLevel.Warning, "bad\nline", valid));
    }

    [Fact]
    public void CookieKernFlash_RoundTripsAcrossIndependentNodesAndConsumesOnce()
    {
        FakeTimeProvider time = new(_fixedNow);
        IDataProtectionProvider sharedKeys = new EphemeralDataProtectionProvider();
        KernFlashOptions options = new();

        // Node A writes a flash message during POST.
        DefaultHttpContext postCtx = new();
        HttpContextAccessor accessorA = new() { HttpContext = postCtx };
        CookieKernFlash flashA = new(accessorA, sharedKeys, options, time);

        flashA.Success("Task created.");
        flashA.Warning("Email verification pending.");

        string setCookieHeader = postCtx.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{options.CookieName}=", setCookieHeader, StringComparison.Ordinal);
        Assert.Contains("httponly", setCookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookieHeader, StringComparison.OrdinalIgnoreCase);

        string cookieValue = ExtractCookieValue(setCookieHeader, options.CookieName);
        Assert.DoesNotContain("Task created", cookieValue, StringComparison.Ordinal);

        // Node B (separate instance sharing Data Protection keys) reads and consumes once on GET.
        DefaultHttpContext getCtx = new();
        getCtx.Request.Headers.Cookie = $"{options.CookieName}={cookieValue}";
        HttpContextAccessor accessorB = new() { HttpContext = getCtx };
        CookieKernFlash flashB = new(accessorB, sharedKeys, options, time);

        IReadOnlyList<KernFlashMessage> peeked = flashB.Peek();
        Assert.Equal(2, peeked.Count);
        Assert.Equal(KernFlashLevel.Success, peeked[0].Level);
        Assert.Equal("Task created.", peeked[0].Text);

        IReadOnlyList<KernFlashMessage> consumed = flashB.Consume();
        Assert.Equal(2, consumed.Count);
        Assert.Equal("Email verification pending.", consumed[1].Text);

        // Subsequent consume in same request returns empty, and response deletes the cookie.
        Assert.Empty(flashB.Consume());
        Assert.Contains($"{options.CookieName}=;", getCtx.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CookieKernFlash_ClearsTamperedAndExpiredCookiesSafely()
    {
        FakeTimeProvider time = new(_fixedNow);
        IDataProtectionProvider sharedKeys = new EphemeralDataProtectionProvider();
        KernFlashOptions options = new() { CookieLifetime = TimeSpan.FromMinutes(2) };

        // Tampered cookie returns empty and clears cookie without throwing.
        DefaultHttpContext tamperedCtx = new();
        tamperedCtx.Request.Headers.Cookie = $"{options.CookieName}=not-valid-protected-data";
        CookieKernFlash tamperedFlash = new(new HttpContextAccessor { HttpContext = tamperedCtx }, sharedKeys, options, time);
        Assert.Empty(tamperedFlash.Consume());
        Assert.Contains($"{options.CookieName}=;", tamperedCtx.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);

        // Expired cookie returns empty and clears cookie.
        DefaultHttpContext writeCtx = new();
        CookieKernFlash writer = new(new HttpContextAccessor { HttpContext = writeCtx }, sharedKeys, options, time);
        writer.Info("Short-lived notice.");
        string cookieValue = ExtractCookieValue(writeCtx.Response.Headers.SetCookie.ToString(), options.CookieName);

        time.Advance(TimeSpan.FromMinutes(3));

        DefaultHttpContext expiredCtx = new();
        expiredCtx.Request.Headers.Cookie = $"{options.CookieName}={cookieValue}";
        CookieKernFlash reader = new(new HttpContextAccessor { HttpContext = expiredCtx }, sharedKeys, options, time);
        Assert.Empty(reader.Consume());
        Assert.Contains($"{options.CookieName}=;", expiredCtx.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CookieKernFlash_EnforcesMaxMessagesCap()
    {
        KernFlashOptions options = new() { MaxMessages = 2 };
        DefaultHttpContext ctx = new();
        CookieKernFlash flash = new(
            new HttpContextAccessor { HttpContext = ctx },
            new EphemeralDataProtectionProvider(),
            options);

        flash.Info("One");
        flash.Info("Two");
        Assert.Throws<InvalidOperationException>(() => flash.Info("Three"));
    }

    [Fact]
    public async Task KernFlashBanner_RendersAccessibleRule16Alerts()
    {
        ServiceCollection services = new();
        await using ServiceProvider sp = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(sp, NullLoggerFactory.Instance);

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ParameterView parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(KernFlashBanner.Messages)] = new KernFlashMessage[]
                {
                    new(KernFlashLevel.Success, "Saved cleanly."),
                    new(KernFlashLevel.Error, "Action failed."),
                },
            });
            HtmlRootComponent output = await renderer.RenderComponentAsync<KernFlashBanner>(parameters);
            return output.ToHtmlString();
        });

        Assert.Contains("kern-alert kern-alert-success", html, StringComparison.Ordinal);
        Assert.Contains("role=\"status\"", html, StringComparison.Ordinal);
        Assert.Contains("Saved cleanly.", html, StringComparison.Ordinal);
        Assert.Contains("kern-alert kern-alert-danger", html, StringComparison.Ordinal);
        Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);
        Assert.Contains("Action failed.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Playground_PostTasksRedirect_DeliversOneTimeFlashToInertiaAndSsr()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<global::Program> app = await KernTestApp<global::Program>.CreateAsync(cancellationToken: ct);
        using HttpClient client = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
        });

        using HttpResponseMessage postResp = await client.PostAsJsonAsync(
            "/tasks",
            new { title = "Flash message task", notes = "Verify PRG flash" },
            ct);
        Assert.Equal(HttpStatusCode.Redirect, postResp.StatusCode);

        // Next Inertia request consumes the one-time flash prop.
        using HttpRequestMessage inertiaReq = new(HttpMethod.Get, "/tasks");
        inertiaReq.Headers.Add("X-Inertia", "true");
        using HttpResponseMessage inertiaResp = await client.SendAsync(inertiaReq, ct);
        Assert.Equal(HttpStatusCode.OK, inertiaResp.StatusCode);

        string json = await inertiaResp.Content.ReadAsStringAsync(ct);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement flashArr = doc.RootElement.GetProperty("props").GetProperty("flash");
        Assert.Equal(1, flashArr.GetArrayLength());
        Assert.Equal("success", flashArr[0].GetProperty("level").GetString());
        Assert.Equal("Task created.", flashArr[0].GetProperty("text").GetString());

        // Reloading /tasks delivers an empty flash array (consumed once).
        using HttpRequestMessage reloadReq = new(HttpMethod.Get, "/tasks");
        reloadReq.Headers.Add("X-Inertia", "true");
        using HttpResponseMessage reloadResp = await client.SendAsync(reloadReq, ct);
        using JsonDocument reloadDoc = JsonDocument.Parse(await reloadResp.Content.ReadAsStringAsync(ct));
        Assert.Equal(0, reloadDoc.RootElement.GetProperty("props").GetProperty("flash").GetArrayLength());
    }

    private static string ExtractCookieValue(string setCookieHeader, string cookieName)
    {
        string prefix = $"{cookieName}=";
        int start = setCookieHeader.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Cookie '{cookieName}' not found in Set-Cookie header.");
        start += prefix.Length;
        int end = setCookieHeader.IndexOf(';', start, StringComparison.Ordinal);
        string raw = end >= 0 ? setCookieHeader[start..end] : setCookieHeader[start..];
        return Uri.UnescapeDataString(raw);
    }
}
