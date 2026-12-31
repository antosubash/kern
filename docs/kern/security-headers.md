# HTTP Security Headers, CSP Nonces & Strict CORS (`Kern.Core.Security`)

`KernSecurityPackage` adds fail-closed HTTP security headers, per-request 128-bit cryptographic Content-Security-Policy (CSP) nonces integrated with Blazor SSR and Inertia/Vite, and strict startup validation for ASP.NET Core CORS policies — with zero new NuGet packages.

## Registration (`Bootstrap/AppOptions.cs`)

```csharp
using Kern.Core.Security;

options.Packages.Add(new KernSecurityPackage(static security =>
{
    // Dev-only Vite HMR origins (ignored in Production):
    security.ContentSecurityPolicy.DevelopmentExtraScriptSrc.Add("http://localhost:5173");
    security.ContentSecurityPolicy.DevelopmentExtraStyleSrc.Add("http://localhost:5173");
    security.ContentSecurityPolicy.DevelopmentExtraConnectSrc.Add("http://localhost:5173");
    security.ContentSecurityPolicy.DevelopmentExtraConnectSrc.Add("ws://localhost:5173");

    // Optional strictly validated ASP.NET Core CORS policy:
    security.AddCorsPolicy("public-api", static cors =>
    {
        cors.AllowedOrigins.Add("https://app.example.com");
    });
}));
```

## Safe Defaults

| Header | Default | Notes |
| --- | --- | --- |
| `X-Content-Type-Options` | `nosniff` | Prevents MIME sniffing |
| `Referrer-Policy` | `strict-origin-when-cross-origin` | Limits cross-origin referrer leakage |
| `X-Frame-Options` | `DENY` | Synced with `frame-ancestors 'none'` |
| `Permissions-Policy` | `camera=(), microphone=(), geolocation=()` | Disables sensitive browser APIs |
| `Strict-Transport-Security` | `max-age=31536000; includeSubDomains` | Emitted only in non-Development over HTTPS |
| `Content-Security-Policy` | `default-src 'self'; script-src 'self' 'nonce-…'; style-src 'self' 'nonce-…'; img-src 'self' data:; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'` | Unique 128-bit Base64 nonce per request |

## Per-Request CSP Nonces

- **Blazor SSR:** `KernUiContext.CspNonce` is populated automatically from `HttpContext.Items` via `KernUiContext.FromHttpContext(httpContext)`.
- **Inertia & Vite:** `InertiaResult` automatically passes the per-request nonce into `KernVite.RenderTagsWithNonce(...)`, attaching `nonce="..."` to dev React Refresh scripts, `@vite/client`, and production manifest `<script>` / `<link rel="stylesheet">` tags.
- **Direct access:** Inject `IKernCspNonceAccessor` or call `KernCspNonce.Get(httpContext)`.

## Fail-Closed Startup Validation (Rules 10 & 11)

`KernSecurityValidator` and `KernCorsValidator` collect all errors at startup before Kestrel binds:

- Rejects `'unsafe-eval'` in any CSP directive unless `AllowUnsafeEval = true` is explicitly acknowledged.
- Rejects wildcard `*` in any CSP directive unless `AllowWildcardSources = true` is explicitly acknowledged.
- Rejects header control characters / CRLF injection and semicolons inside source tokens.
- Rejects CORS wildcard `*` combined with `AllowCredentials = true`, malformed or non-`http`/`https` origins, origins with paths/queries/fragments/trailing slashes/userinfo, and duplicate policy names.

## Automated Verification (`Kern.Verify`)

`SecurityHeadersVerifier` (`framework:security-headers`) runs automatically when `KernSecurityPackage` is registered, asserting required headers, CSP directives, and unique per-request nonces across consecutive requests.
