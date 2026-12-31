using System.Text.Json;
using Kern.Auth;
using Kern.Core;
using Kern.Data;
using Kern.Notes.Data;
using Kern.Notes.Routes;
using Microsoft.AspNetCore.Identity;

namespace Kern.Notes.Bootstrap;

public static class AppOptions
{
    public static KernOptions Create()
    {
        // start.sh / migrate.sh build this from PG_* (with Maximum Pool Size=32); an empty value is reported
        // by KernPostgresValidator at startup instead of failing on the first request.
        string connectionString = Environment.GetEnvironmentVariable("DATABASE_URL") ?? string.Empty;

        KernOptions options = new()
        {
            AppName = "Kern Notes",
            // GET /api/health is part of the contract and must not touch the database, unlike Kern's /up.
            HealthPath = null,
            EnableStaticAssets = false,
            ConfigureServices = static services =>
            {
                // Call AddValidation in the app assembly so ValidationsGenerator emits metadata for app DTOs.
                services.AddValidation();

                // The contract is snake_case; this runs after Kern's camelCase default and overrides it.
                services.ConfigureHttpJsonOptions(static json =>
                    json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

                services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();

                services.AddAuthorizationBuilder()
                    .AddPolicy(ApiRoutes.SessionOnlyPolicy, static policy => policy
                        .AddAuthenticationSchemes(KernAuthDefaults.AuthenticationScheme)
                        .RequireAuthenticatedUser());
            },
        };

        options.Packages.Add(new KernPostgresPackage<NotesDbContext>(postgres =>
        {
            postgres.ConnectionString = connectionString;
        }));

        options.Packages.Add(new KernAuthPackage(auth =>
        {
            auth.PostgresConnectionString = connectionString;
            auth.ApplicationName = "Kern.Notes";
            auth.SameSite = SameSiteMode.Lax;
            // Benchmarks run over plain HTTP, so the cookie must not be Secure-only.
            auth.RequireHttpsCookie = false;
        }));

        options.Routes.Web = WebRoutes.Map;
        options.Routes.Api = ApiRoutes.Map;

        return options;
    }
}
