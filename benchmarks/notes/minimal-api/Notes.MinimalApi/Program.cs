using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Notes.MinimalApi.Auth;
using Notes.MinimalApi.Data;
using Notes.MinimalApi.Endpoints;

const string SmartScheme = "session-or-bearer";

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Notes")
    ?? throw new InvalidOperationException("ConnectionStrings:Notes is not configured.");

builder.Services.AddDbContextPool<NotesDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddSingleton<PostgresTicketStore>();

builder.Services.AddDataProtection()
    .SetApplicationName("notes-minimal-api")
    .PersistKeysToDbContext<NotesDbContext>();

builder.Services.AddAuthentication(SmartScheme)
    .AddPolicyScheme(SmartScheme, null, o => o.ForwardDefaultSelector = ctx =>
        ctx.Request.Headers.Authorization.Count > 0 ? PersonalAccessTokenHandler.SchemeName : CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "notes_session";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(2);
        o.SlidingExpiration = true;
        o.Events.OnRedirectToLogin = ctx => StatusOnly(ctx, StatusCodes.Status401Unauthorized);
        o.Events.OnRedirectToAccessDenied = ctx => StatusOnly(ctx, StatusCodes.Status403Forbidden);
    })
    .AddScheme<AuthenticationSchemeOptions, PersonalAccessTokenHandler>(PersonalAccessTokenHandler.SchemeName, null);

builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
    .Configure<PostgresTicketStore>((o, store) => o.SessionStore = store);

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AuthEndpoints.SessionOnlyPolicy, p => p
        .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser());

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});
builder.Services.AddValidation();
builder.Services.AddProblemDetails();
builder.Services.AddRazorComponents();

var app = builder.Build();

if (args.Contains("migrate"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<NotesDbContext>().Database.MigrateAsync();
    return;
}

app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

app.MapNoteEndpoints();
app.MapAuthEndpoints();

await app.RunAsync();

static Task StatusOnly(RedirectContext<CookieAuthenticationOptions> ctx, int status)
{
    ctx.Response.StatusCode = status;
    return Task.CompletedTask;
}

public partial class Program;
