# OpenAPI Documents

Kern exposes OpenAPI 3.1 documents for API routes using ASP.NET Core's built-in `Microsoft.AspNetCore.OpenApi` package — zero Swashbuckle or NSwag dependencies (Rules 5 & 8).

- **Package & wiring (`Kern.Core.OpenApi`):** `KernOpenApiPackage`, `KernOpenApiOptions`, `KernOpenApiValidator`, `AddKernOpenApi`, `MapKernOpenApi`, and `ExportDeterministicJsonAsync`.
- **Built-in transformers:** `SometimesSchemaTransformer`, `ValidationProblemDetailsSchemaTransformer`, `KernOpenApiDocumentTransformer`, `BearerSecurityOperationTransformer`, and `KernResponseOperationTransformer`.
- **Deterministic export:** `OpenApiDeterministicSerializer` and `openapi:export` CLI command.
- **Verification (`Kern.Verify`):** `OpenApiResponseVerifier` (`framework:openapi-responses`).

## Package & Wiring in `Bootstrap/AppOptions.cs`

Register `KernOpenApiPackage` in `Bootstrap/AppOptions.cs`:

```csharp
using Kern.Core;
using Kern.Core.OpenApi;

KernOptions options = new()
{
    AppName = "MyApp",
    Packages =
    {
        new KernOpenApiPackage(static openApi =>
        {
            openApi.Title = "MyApp API";
            openApi.Version = "1.0.0";
            openApi.Description = "HTTP API reference.";
        }),
    },
};
```

### Configuration Options

| Option | Default | Notes |
| --- | --- | --- |
| `DocumentName` | `"v1"` | Validated ASCII identifier (max 64 chars). |
| `DocumentPath` | `"/openapi/v1.json"` | Rooted HTTP path (or pattern containing `{documentName}`). |
| `RoutePrefix` | `"/api"` | Includes only endpoints matching this prefix boundary (`/api` matches `/api/tasks`, not `/apiv2/tasks`). |
| `ExposeInProduction` | `false` | Fail-closed in Production: HTTP endpoint is not mapped unless `true` or `RequireAuthorizationPolicy` is set. |
| `RequireAuthorizationPolicy` | `null` | Optional ASP.NET Core authorization policy protecting the document endpoint (also permits exposure in Production). |
| `Title` | `null` | Falls back to `IHostEnvironment.ApplicationName` or `"API"`. |
| `Version` | `"1.0.0"` | API version string in `info.version`. |
| `Description` | `null` | Optional description in `info.description`. |
| `BearerSchemeName` | `"Bearer"` | Security scheme key under `components.securitySchemes`. |
| `SpecVersion` | `OpenApiSpecVersion.OpenApi3_1` | OpenAPI specification version emitted by the endpoint and `openapi:export`. |
| `EnableSometimesTransformer` | `true` | Unwraps `Sometimes<T>` to `T` and removes it from parent `required` arrays. |
| `EnableValidationProblemTransformer` | `true` | Normalizes `ValidationProblemDetails` and adds `400` responses to parameterized endpoints. |
| `EnableSecuritySchemeTransformer` | `true` | Registers HTTP Bearer scheme and attaches scopes and `401`/`403` responses on authorized operations. |
| `EnableKernResponseTransformers` | `true` | Documents `429` for rate-limited routes and `409`/`422` + `Idempotency-Key` header for idempotent routes. |
| `ConfigureOpenApi` | `null` | Escape hatch for customizing ASP.NET Core's `OpenApiOptions` directly (Rule 8). |

Startup validation (`KernOpenApiValidator`) collects and reports all invalid options together before the first request (Rules 10 & 11).

## Fail-Closed Production Exposure

By default, `ExposeInProduction` is `false` and `RequireAuthorizationPolicy` is `null`:

- In **Development**, **Testing**, and **Staging**, `GET /openapi/v1.json` serves the deterministic JSON document.
- In **Production**, the endpoint is **not mapped** (returns `404 Not Found`) unless you explicitly set `ExposeInProduction = true` or configure `RequireAuthorizationPolicy`.
- `IOpenApiDocumentProvider` remains registered in DI in all environments so CI pipelines can still run `kern openapi:export` without exposing the live endpoint.

## Built-In Transformers

1. **`Sometimes<T>` (`SometimesSchemaTransformer`):** Unwraps `Sometimes<T>` PATCH fields to their inner schema `T` (preserving nullable annotations and data-annotation bounds like `[StringLength]`) and removes them from the parent object's `required` list.
2. **`ValidationProblemDetails` (`ValidationProblemDetailsSchemaTransformer`):** Ensures the RFC 9457 `ValidationProblemDetails` component schema is normalized and attaches `400 Bad Request` (`application/problem+json`) to endpoints with parameters or `ProducesValidationProblem()`.
3. **Bearer Token & Scopes (`KernOpenApiDocumentTransformer`, `BearerSecurityOperationTransformer`):** Registers an HTTP `bearer` security scheme, attaches security requirements with sorted scopes read from `Kern.Auth`'s `RequireScope` / `RequireApiTokenScope` (`IKernScopeRequirement`) or `.WithOpenApiScopes(...)`, and documents `401` (plus `403` when roles, policies, or scopes are required).
4. **Kern Operational Responses (`KernResponseOperationTransformer`):**
   - Rate-limited endpoints (`.RequireRateLimiting(...)` not overridden by `.DisableRateLimiting()`) gain `429 Too Many Requests` with `Retry-After` and `{ error, retryAfterSeconds }`.
   - Idempotent endpoints (`.RequireIdempotency(...)`) gain the `Idempotency-Key` header parameter plus `409 Conflict` and `422 Unprocessable Entity` responses.

## Annotating Endpoints

```csharp
routes.MapGet("/widgets", ListWidgets)
    .WithName("api.widgets.index")
    .WithTags("Widgets")
    .WithSummary("List widgets")
    .Produces<IReadOnlyList<Widget>>(StatusCodes.Status200OK)
    .WithOpenApiScopes("widgets:read");

routes.MapGet("/internal/raw-stream", StreamHandler)
    .ExcludeFromOpenApiResponseVerification("Streams raw NDJSON without a fixed schema.");
```

## CLI Export (`openapi:export`)

Export the document as canonical, recursively key-sorted JSON with LF newlines for CI diffing:

```bash
# Write to stdout
kern openapi:export

# Write to a file
kern openapi:export --output openapi.v1.json

# Select a specific document name
kern openapi:export --document v1 --output openapi.v1.json
```

Unknown flags, duplicate flags, missing values, and unexpected positional arguments fail loudly with exit code `1` (Rule 11).

## Verification (`Kern.Verify`)

`OpenApiResponseVerifier` (`framework:openapi-responses`) runs automatically inside `kern verify`:

- Skips cleanly when `KernOpenApiPackage` is not registered.
- Fails if any non-excluded route under `RoutePrefix` is missing from the OpenAPI document or declares zero responses.
- Honors `.ExcludeFromOpenApiResponseVerification("reason")` and ASP.NET Core's `.ExcludeFromDescription()`.

## Related Guides

- [Routing & Blazor SSR](./routing-and-ssr.md)
- [HTTP Idempotency](./idempotency.md)
- [Rate Limiting](./rate-limiting.md)
- [Authentication](./auth.md)
- [Verification Framework](./verification.md)
