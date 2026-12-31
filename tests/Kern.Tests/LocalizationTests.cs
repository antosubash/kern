using System.Net;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Localization;
using Kern.Core.UI;
using Kern.Playground.Bootstrap;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Kern.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void Validation_RejectsInvalidCulturesPathsAndOptions()
    {
        Assert.Throws<ArgumentException>(() =>
            KernLocalizationValidation.ValidateOptions(new KernLocalizationOptions { DefaultCulture = "" }));
        Assert.Throws<ArgumentException>(() =>
            KernLocalizationValidation.ValidateOptions(new KernLocalizationOptions { DefaultCulture = "en;drop" }));

        KernLocalizationOptions missingDefault = new() { DefaultCulture = "de" };
        Assert.Throws<ArgumentException>(() => KernLocalizationValidation.ValidateOptions(missingDefault));

        Assert.Throws<ArgumentException>(() =>
            KernLocalizationValidation.ValidateOptions(new KernLocalizationOptions { ResourcesPath = "../secret" }));
        Assert.Throws<ArgumentException>(() =>
            KernLocalizationValidation.ValidateOptions(new KernLocalizationOptions { CultureCookieName = "bad;cookie" }));
    }

    [Fact]
    public void Localizer_LoadsJsonAndInlineCatalogs_HandlesFallbackPluralAndStrictMissingKey()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-i18n-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "en.json"), """{"greeting":"Hello {0}","only.en":"Fallback"}""");
            File.WriteAllText(Path.Combine(tempDir, "de.json"), """{"greeting":"Hallo {0}"}""");

            KernLocalizationOptions opts = new()
            {
                DefaultCulture = "en",
                ResourcesPath = tempDir,
                ThrowOnMissingKey = true,
            };
            opts.SupportedCultures.Add("de");
            opts.AddCatalog("en", new Dictionary<string, string>
            {
                ["items.one"] = "{0} item",
                ["items.other"] = "{0} items",
            });
            opts.AddCatalog("de", new Dictionary<string, string>
            {
                ["items.one"] = "{0} Eintrag",
                ["items.other"] = "{0} Einträge",
            });

            KernLocalizer localizer = new(opts);

            Assert.Equal("Hallo {0}", localizer.Get("greeting", "de"));
            Assert.Equal("Fallback", localizer.Get("only.en", "de"));
            Assert.Equal("1 Eintrag", localizer.Plural("items.one", "items.other", 1, "de"));
            Assert.Equal("5 Einträge", localizer.Plural("items.one", "items.other", 5, "de"));
            Assert.Throws<KeyNotFoundException>(() => localizer.Get("missing.key", "de"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Middleware_ResolvesQueryCookieAcceptLanguage_AndRejectsUnsupportedCultures()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernLocalizationPackage(static loc =>
        {
            loc.DefaultCulture = "en";
            loc.SupportedCultures.Add("de");
            loc.AddCatalog("en", new Dictionary<string, string> { ["hello"] = "Hello" });
            loc.AddCatalog("de", new Dictionary<string, string> { ["hello"] = "Hallo" });
        }));
        options.Routes.Api = static api =>
        {
            api.MapGet("/locale", static (HttpContext ctx, IKernLocalizer localizer) =>
                Results.Ok(new
                {
                    locale = localizer.CurrentCulture.Name,
                    htmlLang = KernUiContext.FromHttpContext(ctx).HtmlLang,
                    hello = localizer.Get("hello"),
                }));
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        // Default -> en
        using JsonDocument defDoc = JsonDocument.Parse(await (await client.GetAsync(new Uri("/api/locale", UriKind.Relative), ct)).Content.ReadAsStringAsync(ct));
        Assert.Equal("en", defDoc.RootElement.GetProperty("locale").GetString());
        Assert.Equal("Hello", defDoc.RootElement.GetProperty("hello").GetString());

        // Accept-Language: fr-FR;q=0.9, de-AT;q=0.8 -> matches supported "de" (parent tag)
        using HttpRequestMessage acceptReq = new(HttpMethod.Get, new Uri("/api/locale", UriKind.Relative));
        acceptReq.Headers.Add("Accept-Language", "fr-FR;q=0.9, de-AT;q=0.8");
        using JsonDocument acceptDoc = JsonDocument.Parse(await (await client.SendAsync(acceptReq, ct)).Content.ReadAsStringAsync(ct));
        Assert.Equal("de", acceptDoc.RootElement.GetProperty("locale").GetString());
        Assert.Equal("de", acceptDoc.RootElement.GetProperty("htmlLang").GetString());
        Assert.Equal("Hallo", acceptDoc.RootElement.GetProperty("hello").GetString());

        // Cookie overrides Accept-Language
        using HttpRequestMessage cookieReq = new(HttpMethod.Get, new Uri("/api/locale", UriKind.Relative));
        cookieReq.Headers.Add("Cookie", "kern.locale=de");
        cookieReq.Headers.Add("Accept-Language", "en-US");
        using JsonDocument cookieDoc = JsonDocument.Parse(await (await client.SendAsync(cookieReq, ct)).Content.ReadAsStringAsync(ct));
        Assert.Equal("de", cookieDoc.RootElement.GetProperty("locale").GetString());

        // Query param overrides cookie, while unsupported query falls back to cookie/default.
        using HttpRequestMessage queryReq = new(HttpMethod.Get, new Uri("/api/locale?lang=en", UriKind.Relative));
        queryReq.Headers.Add("Cookie", "kern.locale=de");
        using JsonDocument queryDoc = JsonDocument.Parse(await (await client.SendAsync(queryReq, ct)).Content.ReadAsStringAsync(ct));
        Assert.Equal("en", queryDoc.RootElement.GetProperty("locale").GetString());

        using HttpRequestMessage badQueryReq = new(HttpMethod.Get, new Uri("/api/locale?lang=zz-INVALID", UriKind.Relative));
        using JsonDocument badDoc = JsonDocument.Parse(await (await client.SendAsync(badQueryReq, ct)).Content.ReadAsStringAsync(ct));
        Assert.Equal("en", badDoc.RootElement.GetProperty("locale").GetString());
    }

    [Fact]
    public async Task Playground_SharesTranslationsInInertiaResponse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create(databaseConnectionString: null, redisConnectionString: null, redisKeyPrefix: null);
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static builder => builder.WebHost.UseTestServer();

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        using HttpRequestMessage req = new(HttpMethod.Get, new Uri("/?lang=de", UriKind.Relative));
        req.Headers.Add("X-Inertia", "true");
        HttpResponseMessage resp = await client.SendAsync(req, ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        string body = await resp.Content.ReadAsStringAsync(ct);
        Assert.Contains("\"locale\":\"de\"", body, StringComparison.Ordinal);
        Assert.Contains("\"tasks.title\":\"Aufgaben\"", body, StringComparison.Ordinal);
    }
}
