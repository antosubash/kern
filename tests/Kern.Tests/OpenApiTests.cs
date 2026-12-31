using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using Kern.Auth;
using Kern.Core;
using Kern.Core.Idempotency;
using Kern.Core.OpenApi;
using Kern.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kern.Tests;

public sealed class OpenApiTests
{
    [Fact]
    public async Task Transformers_UnwrapSometimes_DocumentValidationBearerRateLimitAndIdempotency()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = BuildTestApp(
            environmentName: Environments.Development,
            configureApi: static api =>
            {
                api.MapGet("/ping", static () => TypedResults.Ok("pong"))
                    .WithName("api.ping");

                api.MapPatch(
                    "/items/{id:int}",
                    static (int id, SamplePatchItemRequest body) => TypedResults.Ok(new { id, body.Title.Value }))
                    .WithName("api.items.patch")
                    .Produces<SampleItemResponse>(StatusCodes.Status200OK);

                api.MapPost(
                    "/items",
                    static (SampleCreateItemRequest body) => TypedResults.Created("/api/items/1", new SampleItemResponse(1, body.Title)))
                    .RequireIdempotency(required: true)
                    .WithName("api.items.create")
                    .Produces<SampleItemResponse>(StatusCodes.Status201Created);

                api.MapPost(
                    "/items/optional-idem",
                    static (SampleCreateItemRequest body) => TypedResults.Ok(new SampleItemResponse(1, body.Title)))
                    .RequireIdempotency()
                    .WithName("api.items.optionalIdem")
                    .Produces<SampleItemResponse>(StatusCodes.Status200OK);

                RouteGroupBuilder limited = api.MapGroup("/limited").RequireRateLimiting("api-limit");
                limited.MapGet("/hits", static () => TypedResults.Ok(new { ok = true }))
                    .WithName("api.limited.hits");
                limited.MapGet("/exempt", static () => TypedResults.Ok(new { ok = true }))
                    .DisableRateLimiting()
                    .WithName("api.limited.exempt");

                api.MapGet("/secured", static () => TypedResults.Ok(new { ok = true }))
                    .RequireAuthorization(static policy => policy.RequireScope("items:write", "items:read"))
                    .WithName("api.secured");

                api.MapGet("/scoped-meta", static () => TypedResults.Ok(new { ok = true }))
                    .RequireAuthorization()
                    .WithOpenApiScopes("custom:read")
                    .WithName("api.scopedMeta");

                api.MapGet("/public-override", static () => TypedResults.Ok(new { ok = true }))
                    .RequireAuthorization()
                    .AllowAnonymous()
                    .WithName("api.publicOverride");
            },
            configureExtraBare: static bare =>
            {
                bare.MapGet("/web/home", static () => "home").WithName("web.home");
                bare.MapGet("/apiv2/other", static () => "other").WithName("apiv2.other");
            },
            includeAuthAndRateLimit: true);

        await app.StartAsync(cancellationToken);
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        // Route prefix filtering: /api/* included; /web/home, /apiv2/other, /up, /openapi/v1.json excluded.
        JsonElement paths = root.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/ping", out _));
        Assert.True(paths.TryGetProperty("/api/items/{id}", out JsonElement patchPath));
        Assert.False(paths.TryGetProperty("/web/home", out _));
        Assert.False(paths.TryGetProperty("/apiv2/other", out _));
        Assert.False(paths.TryGetProperty("/up", out _));
        Assert.False(paths.TryGetProperty("/openapi/v1.json", out _));

        // Parameterless GET /api/ping has no spurious 400 ValidationProblemDetails.
        JsonElement pingOp = paths.GetProperty("/api/ping").GetProperty("get");
        Assert.False(pingOp.GetProperty("responses").TryGetProperty("400", out _));

        // Sometimes<T> unwrapping and removal from required.
        JsonElement schemas = root.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.TryGetProperty("SamplePatchItemRequest", out JsonElement patchSchema));
        JsonElement patchProps = patchSchema.GetProperty("properties");

        JsonElement titleSchema = patchProps.GetProperty("title");
        Assert.Equal("string", titleSchema.GetProperty("type").GetString());
        Assert.Equal(2, titleSchema.GetProperty("minLength").GetInt32());
        Assert.Equal(100, titleSchema.GetProperty("maxLength").GetInt32());

        JsonElement notesSchema = patchProps.GetProperty("notes");
        Assert.Equal(JsonValueKind.Array, notesSchema.GetProperty("type").ValueKind);
        Assert.Contains(notesSchema.GetProperty("type").EnumerateArray(), static e => e.GetString() == "null");
        Assert.Contains(notesSchema.GetProperty("type").EnumerateArray(), static e => e.GetString() == "string");
        Assert.Equal(500, notesSchema.GetProperty("maxLength").GetInt32());

        JsonElement doneSchema = patchProps.GetProperty("done");
        Assert.Equal("boolean", doneSchema.GetProperty("type").GetString());

        Assert.DoesNotContain(schemas.EnumerateObject(), static p => p.Name.StartsWith("SometimesOf", StringComparison.Ordinal));

        if (patchSchema.TryGetProperty("required", out JsonElement requiredProps))
        {
            string[] req = [.. requiredProps.EnumerateArray().Select(static e => e.GetString()!)];
            Assert.DoesNotContain("title", req);
            Assert.DoesNotContain("notes", req);
            Assert.DoesNotContain("done", req);
        }

        // ValidationProblemDetails component & 400 response.
        Assert.True(schemas.TryGetProperty("ValidationProblemDetails", out JsonElement problemSchema));
        Assert.True(problemSchema.GetProperty("properties").TryGetProperty("errors", out _));
        JsonElement patchOp = patchPath.GetProperty("patch");
        Assert.True(patchOp.GetProperty("responses").TryGetProperty("400", out JsonElement badReq));
        Assert.True(badReq.GetProperty("content").TryGetProperty("application/problem+json", out _));

        // Idempotency (required: true and required: false).
        JsonElement createOp = paths.GetProperty("/api/items").GetProperty("post");
        Assert.True(createOp.GetProperty("responses").TryGetProperty("409", out _));
        Assert.True(createOp.GetProperty("responses").TryGetProperty("422", out _));
        JsonElement requiredIdemParam = createOp.GetProperty("parameters").EnumerateArray()
            .Single(static p => p.GetProperty("name").GetString() == IdempotencyDefaults.HeaderName);
        Assert.True(requiredIdemParam.GetProperty("required").GetBoolean());

        JsonElement optionalIdemOp = paths.GetProperty("/api/items/optional-idem").GetProperty("post");
        JsonElement optionalIdemParam = optionalIdemOp.GetProperty("parameters").EnumerateArray()
            .Single(static p => p.GetProperty("name").GetString() == IdempotencyDefaults.HeaderName);
        Assert.False(optionalIdemParam.TryGetProperty("required", out JsonElement optionalReq) && optionalReq.GetBoolean());

        // Rate limiting 429 + DisableRateLimiting override.
        JsonElement limitedOp = paths.GetProperty("/api/limited/hits").GetProperty("get");
        Assert.True(limitedOp.GetProperty("responses").TryGetProperty("429", out JsonElement tooMany));
        Assert.True(tooMany.GetProperty("headers").TryGetProperty("Retry-After", out _));
        JsonElement exemptOp = paths.GetProperty("/api/limited/exempt").GetProperty("get");
        Assert.False(exemptOp.GetProperty("responses").TryGetProperty("429", out _));

        // Bearer security scheme & sorted scopes.
        JsonElement secScheme = root.GetProperty("components").GetProperty("securitySchemes").GetProperty("Bearer");
        Assert.Equal("http", secScheme.GetProperty("type").GetString());
        Assert.Equal("bearer", secScheme.GetProperty("scheme").GetString());

        JsonElement securedOp = paths.GetProperty("/api/secured").GetProperty("get");
        string[] scopes = [.. securedOp.GetProperty("security")[0].GetProperty("Bearer").EnumerateArray().Select(static e => e.GetString()!)];
        Assert.Equal(["items:read", "items:write"], scopes);
        Assert.True(securedOp.GetProperty("responses").TryGetProperty("401", out _));
        Assert.True(securedOp.GetProperty("responses").TryGetProperty("403", out _));

        JsonElement scopedMetaOp = paths.GetProperty("/api/scoped-meta").GetProperty("get");
        string[] customScopes = [.. scopedMetaOp.GetProperty("security")[0].GetProperty("Bearer").EnumerateArray().Select(static e => e.GetString()!)];
        Assert.Equal(["custom:read"], customScopes);

        JsonElement publicOverrideOp = paths.GetProperty("/api/public-override").GetProperty("get");
        Assert.False(publicOverrideOp.TryGetProperty("security", out _));

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Production_HidesEndpointByDefault_ButAllowsExport()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = BuildTestApp(
            environmentName: Environments.Production,
            configureApi: static api => api.MapGet("/ping", static () => "pong").WithName("api.ping"));

        await app.StartAsync(cancellationToken);
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        string? exported = await KernOpenApiExtensions.ExportDeterministicJsonAsync(app.Services, cancellationToken: cancellationToken);
        Assert.NotNull(exported);
        Assert.Contains("\"/api/ping\"", exported, StringComparison.Ordinal);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Production_ExposesEndpointWhenOptedInOrProtectedByPolicy()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        await using WebApplication exposedApp = BuildTestApp(
            environmentName: Environments.Production,
            configureOpenApi: static openApi => openApi.ExposeInProduction = true,
            configureApi: static api => api.MapGet("/ping", static () => "pong").WithName("api.ping"));

        await exposedApp.StartAsync(cancellationToken);
        using HttpClient exposedClient = exposedApp.GetTestClient();
        using HttpResponseMessage exposedResp = await exposedClient.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, exposedResp.StatusCode);
        await exposedApp.StopAsync(cancellationToken);

        await using WebApplication protectedApp = BuildTestApp(
            environmentName: Environments.Production,
            configureOpenApi: static openApi => openApi.RequireAuthorizationPolicy = "DocsPolicy",
            configureApi: static api => api.MapGet("/ping", static () => "pong").WithName("api.ping"),
            includeAuthAndRateLimit: true,
            configureExtraServices: static services =>
                services.AddAuthorizationBuilder().AddPolicy("DocsPolicy", static p => p.RequireAuthenticatedUser()));

        await protectedApp.StartAsync(cancellationToken);
        using HttpClient protectedClient = protectedApp.GetTestClient();
        using HttpResponseMessage protectedResp = await protectedClient.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.Found, protectedResp.StatusCode);
        Assert.Contains("/login", protectedResp.Headers.Location?.OriginalString, StringComparison.Ordinal);
        await protectedApp.StopAsync(cancellationToken);
    }

    [Fact]
    public void Validator_AggregatesAllBadInputsAtOnce()
    {
        KernOpenApiOptions invalid = new()
        {
            DocumentName = "bad name!",
            DocumentPath = "openapi/v1.json?foo=bar",
            RoutePrefix = "api/../secret",
            Version = "   ",
            Title = new string('a', KernOpenApiValidator.MaxTitleLength + 1),
            BearerSchemeName = "bad scheme",
            RequireAuthorizationPolicy = "   ",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernOpenApiValidator.Validate(invalid));
        Assert.Contains(ex.Errors, static e => e.Contains("OpenApi.DocumentName", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("OpenApi.DocumentPath", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("OpenApi.RoutePrefix", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("OpenApi.Version", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("OpenApi.Title", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("OpenApi.BearerSchemeName", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("OpenApi.RequireAuthorizationPolicy", StringComparison.Ordinal));
    }

    [Fact]
    public void MetadataExtensions_RejectInvalidScopesAndBlankOptOutReasons()
    {
        RouteGroupBuilder group = WebApplication.CreateBuilder([]).Build().MapGroup("/api");
        Assert.Throws<ArgumentException>(() => group.WithOpenApiScopes());
        Assert.Throws<ArgumentException>(() => group.WithOpenApiScopes("bad scope"));
        Assert.Throws<ArgumentException>(() => group.ExcludeFromOpenApiResponseVerification("   "));
    }

    private static WebApplication BuildTestApp(
        string environmentName,
        Action<KernOpenApiOptions>? configureOpenApi = null,
        Action<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder>? configureApi = null,
        Action<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder>? configureExtraBare = null,
        bool includeAuthAndRateLimit = false,
        Action<IServiceCollection>? configureExtraServices = null)
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            EnableRazorComponents = false,
            ConfigureBuilder = builder =>
            {
                builder.Environment.EnvironmentName = environmentName;
                builder.WebHost.UseTestServer();
            },
            ConfigureServices = services =>
            {
                services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                services.AddSingleton(new KernIdempotencyOptions());
                configureExtraServices?.Invoke(services);
            },
            ConfigureMiddleware = app => app.UseMiddleware<KernIdempotencyBufferingMiddleware>(),
        };

        if (includeAuthAndRateLimit)
        {
            options.Packages.Add(new KernAuthPackage(static auth => auth.ApplicationName = "OpenApiTests"));
            options.Packages.Add(new KernRateLimitingPackage(static rl =>
                rl.AddFixedWindow("api-limit", permitLimit: 5, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByIp)));
        }

        options.Packages.Add(new KernOpenApiPackage(configureOpenApi));
        options.Routes.Api = configureApi;
        options.Routes.Bare = configureExtraBare;

        return KernApp.Build([], options);
    }

    internal sealed record SampleItemResponse(int Id, string Title);

    internal sealed class SampleCreateItemRequest
    {
        [Required]
        [StringLength(100, MinimumLength = 2)]
        public string Title { get; set; } = string.Empty;
    }

    internal sealed class SamplePatchItemRequest
    {
        [Required]
        [StringLength(100, MinimumLength = 2)]
        public Sometimes<string> Title { get; set; }

        [StringLength(500)]
        public Sometimes<string?> Notes { get; set; }

        public Sometimes<bool> Done { get; set; }
    }
}
