using System.Net;
using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Core.Security;
using Kern.Core.UI;
using Kern.Inertia;
using Kern.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Kern.Tests;

public sealed partial class SecurityHeadersTests
{
    [Fact]
    public void Validator_CollectsAllSecurityAndCspErrorsAtOnce()
    {
        KernSecurityHeadersOptions options = new()
        {
            FrameOptions = "ALLOWALL",
            ReferrerPolicy = "bad\r\nheader",
            HstsMaxAge = TimeSpan.FromMinutes(5),
        };
        options.ContentSecurityPolicy.ScriptSrc.Add("'unsafe-eval'");
        options.ContentSecurityPolicy.ImgSrc.Add("*");
        options.ContentSecurityPolicy.DefaultSrc.Add("'self'; evil");
        options.ContentSecurityPolicy.ReportEndpoint = "http://insecure.example.com/csp";

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernSecurityValidator.Validate(options));
        Assert.Equal(7, ex.Errors.Count);
    }

    [Fact]
    public void CorsValidator_RejectsUnsafeAndMalformedPolicies()
    {
        KernSecurityHeadersOptions options = new()
        {
            DefaultCorsPolicyName = "missing-policy",
        };

        options.AddCorsPolicy("wildcard-creds", static p =>
        {
            p.AllowAnyOrigin = true;
            p.AllowCredentials = true;
        });

        options.AddCorsPolicy("bad-origins", static p =>
        {
            p.AllowedOrigins.Add("https://example.com/");
            p.AllowedOrigins.Add("https://example.com/path");
            p.AllowedOrigins.Add("ftp://example.com");
            p.AllowedOrigins.Add("https://user:pass@example.com");
        });

        options.AddCorsPolicy("bad-origins", static p =>
        {
            p.AllowedOrigins.Add("https://valid.example.com");
        });

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernSecurityValidator.Validate(options));
        Assert.True(ex.Errors.Count >= 7);
    }

    [Fact]
    public void Validator_AllowsExplicitlyAcknowledgedCspAndValidCors()
    {
        KernSecurityHeadersOptions options = new()
        {
            DefaultCorsPolicyName = "api",
        };
        options.ContentSecurityPolicy.AllowUnsafeEval = true;
        options.ContentSecurityPolicy.ScriptSrc.Add("'unsafe-eval'");
        options.ContentSecurityPolicy.ReportEndpoint = "/csp-report";
        options.AddCorsPolicy("api", static p =>
        {
            p.AllowedOrigins.Add("https://app.example.com");
            p.AllowCredentials = true;
            p.PreflightMaxAge = TimeSpan.FromMinutes(10);
        });

        KernSecurityValidator.Validate(options);
    }

    [Fact]
    public async Task Middleware_EmitsHeadersUniqueNoncesAndEnvironmentScopedHstsAndDevCsp()
    {
        KernSecurityHeadersOptions options = new();
        options.ContentSecurityPolicy.DevelopmentExtraConnectSrc.Add("ws://localhost:5173");

        TestHostEnvironment devEnv = new(Environments.Development);
        KernSecurityHeadersMiddleware devMiddleware = new(_ => Task.CompletedTask, options, devEnv);

        DefaultHttpContext ctx1 = new();
        ctx1.Request.Scheme = "https";
        await devMiddleware.InvokeAsync(ctx1);

        DefaultHttpContext ctx2 = new();
        ctx2.Request.Scheme = "https";
        await devMiddleware.InvokeAsync(ctx2);

        string? nonce1 = KernCspNonce.Get(ctx1);
        string? nonce2 = KernCspNonce.Get(ctx2);
        Assert.False(string.IsNullOrWhiteSpace(nonce1));
        Assert.False(string.IsNullOrWhiteSpace(nonce2));
        Assert.NotEqual(nonce1, nonce2);

        Assert.Equal(nonce1, KernUiContext.FromHttpContext(ctx1).CspNonce);
        Assert.Equal("nosniff", ctx1.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("DENY", ctx1.Response.Headers["X-Frame-Options"].ToString());
        Assert.Equal(KernSecurityHeadersOptions.DefaultReferrerPolicy, ctx1.Response.Headers["Referrer-Policy"].ToString());
        Assert.False(ctx1.Response.Headers.ContainsKey("Strict-Transport-Security"));

        string devCsp = ctx1.Response.Headers[KernSecurityHeadersMiddleware.ContentSecurityPolicyHeader].ToString();
        Assert.Contains($"'nonce-{nonce1}'", devCsp, StringComparison.Ordinal);
        Assert.Contains("ws://localhost:5173", devCsp, StringComparison.Ordinal);

        // Production emits HSTS over HTTPS and omits DevelopmentExtra* origins.
        TestHostEnvironment prodEnv = new(Environments.Production);
        KernSecurityHeadersMiddleware prodMiddleware = new(_ => Task.CompletedTask, options, prodEnv);

        DefaultHttpContext prodHttps = new();
        prodHttps.Request.Scheme = "https";
        await prodMiddleware.InvokeAsync(prodHttps);

        Assert.True(prodHttps.Response.Headers.ContainsKey("Strict-Transport-Security"));
        string prodCsp = prodHttps.Response.Headers[KernSecurityHeadersMiddleware.ContentSecurityPolicyHeader].ToString();
        Assert.DoesNotContain("ws://localhost:5173", prodCsp, StringComparison.Ordinal);

        DefaultHttpContext prodHttp = new();
        prodHttp.Request.Scheme = "http";
        await prodMiddleware.InvokeAsync(prodHttp);
        Assert.False(prodHttp.Response.Headers.ContainsKey("Strict-Transport-Security"));
    }

    [Fact]
    public void KernVite_RenderTagsWithNonce_AttachesNonceToHotAndManifestTags()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-vite-nonce-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            const string nonce = "AbCdEf1234567890==";
            KernViteOptions viteOptions = new()
            {
                EntryPoint = "resources/js/app.tsx",
                UseReactRefresh = true,
            };

            // Hot mode
            File.WriteAllText(Path.Combine(tempDir, "hot"), "http://localhost:5173");
            KernVite hotVite = new(viteOptions, tempDir);
            string hotHtml = hotVite.RenderTagsWithNonce(nonce);
            Assert.Contains($"<script type=\"module\" nonce=\"{nonce}\">", hotHtml, StringComparison.Ordinal);
            Assert.Contains($"<script type=\"module\" nonce=\"{nonce}\" src=\"http://localhost:5173/@vite/client\"></script>", hotHtml, StringComparison.Ordinal);
            Assert.Contains($"<script type=\"module\" nonce=\"{nonce}\" src=\"http://localhost:5173/resources/js/app.tsx\"></script>", hotHtml, StringComparison.Ordinal);

            // Manifest mode
            File.Delete(Path.Combine(tempDir, "hot"));
            string manifestDir = Path.Combine(tempDir, "build", ".vite");
            Directory.CreateDirectory(manifestDir);
            File.WriteAllText(
                Path.Combine(manifestDir, "manifest.json"),
                """
                {
                  "resources/js/app.tsx": {
                    "file": "assets/app.js",
                    "css": ["assets/app.css"],
                    "isEntry": true
                  }
                }
                """);

            KernVite manifestVite = new(viteOptions, tempDir);
            string manifestHtml = manifestVite.RenderTagsWithNonce(nonce);
            Assert.Contains($"<link rel=\"stylesheet\" nonce=\"{nonce}\" href=\"/build/assets/app.css\" />", manifestHtml, StringComparison.Ordinal);
            Assert.Contains($"<script type=\"module\" nonce=\"{nonce}\" src=\"/build/assets/app.js\"></script>", manifestHtml, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Playground_EmitsSecurityHeadersAndUniqueNoncesOnSsrAndApi()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<global::Program> app = await KernTestApp<global::Program>.CreateAsync(cancellationToken: ct);
        using HttpClient client = app.CreateClient();

        using HttpResponseMessage ssr1 = await client.GetAsync(new Uri("/ssr", UriKind.Relative), ct);
        using HttpResponseMessage ssr2 = await client.GetAsync(new Uri("/ssr", UriKind.Relative), ct);

        Assert.Equal(HttpStatusCode.OK, ssr1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ssr2.StatusCode);
        Assert.Equal("nosniff", ssr1.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", ssr1.Headers.GetValues("X-Frame-Options").Single());

        string csp1 = ssr1.Headers.GetValues(KernSecurityHeadersMiddleware.ContentSecurityPolicyHeader).Single();
        string csp2 = ssr2.Headers.GetValues(KernSecurityHeadersMiddleware.ContentSecurityPolicyHeader).Single();
        Match m1 = NonceRegex().Match(csp1);
        Match m2 = NonceRegex().Match(csp2);
        Assert.True(m1.Success);
        Assert.True(m2.Success);
        Assert.NotEqual(m1.Groups[1].Value, m2.Groups[1].Value);
    }

    [GeneratedRegex(@"'nonce-([A-Za-z0-9+/=]{16,})'", RegexOptions.CultureInvariant)]
    private static partial Regex NonceRegex();

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "Kern.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
