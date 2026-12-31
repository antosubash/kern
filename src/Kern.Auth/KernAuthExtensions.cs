using Kern.Auth.Commands;
using Kern.Auth.Stores;
using Kern.Core;
using Kern.Realtime;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Kern.Auth;

public static class KernAuthExtensions
{
    public static IServiceCollection AddKernAuth(
        this IServiceCollection services,
        Action<KernAuthOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernAuthOptions options = new();
        configure?.Invoke(options);
        KernAuthValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);

        if (options.PostgresConnectionString is not null)
        {
            string normalizedConnectionString = Kern.Data.KernDataExtensions.ApplyDefaultPerformanceSettings(options.PostgresConnectionString);
            bool useClientClock = options.UseClientClock;

            services.AddSingleton(_ => new KernAuthPostgresDataSource(normalizedConnectionString));

            services.AddSingleton<IAuthSessionStore>(sp =>
                new PostgresAuthSessionStore(
                    sp.GetRequiredService<KernAuthPostgresDataSource>().DataSource,
                    sp.GetRequiredService<TimeProvider>(),
                    useClientClock));

            services.AddSingleton<IApiTokenStore>(sp =>
                new PostgresApiTokenStore(
                    sp.GetRequiredService<KernAuthPostgresDataSource>().DataSource,
                    sp.GetRequiredService<TimeProvider>(),
                    useClientClock));

            services.AddSingleton<IAuthTokenStore>(sp =>
                new PostgresAuthTokenStore(
                    sp.GetRequiredService<KernAuthPostgresDataSource>().DataSource,
                    sp.GetRequiredService<TimeProvider>(),
                    useClientClock));

            services.AddSingleton<ITwoFactorStore>(sp =>
                new PostgresTwoFactorStore(
                    normalizedConnectionString,
                    sp.GetRequiredService<TimeProvider>(),
                    useClientClock));

            services.AddSingleton<IPasskeyStore>(sp =>
                new PostgresPasskeyStore(
                    normalizedConnectionString,
                    sp.GetRequiredService<TimeProvider>(),
                    useClientClock));

            services.AddSingleton<IPasskeyChallengeStore>(sp =>
                new PostgresPasskeyChallengeStore(
                    normalizedConnectionString,
                    sp.GetRequiredService<TimeProvider>(),
                    useClientClock));

            services.AddSingleton<IXmlRepository>(sp =>
                new PostgresDataProtectionKeyRepository(
                    sp.GetRequiredService<KernAuthPostgresDataSource>().DataSource,
                    sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<IAuthSessionStore>(sp =>
                new InMemoryAuthSessionStore(sp.GetRequiredService<TimeProvider>()));

            services.AddSingleton<IApiTokenStore>(sp =>
                new InMemoryApiTokenStore(sp.GetRequiredService<TimeProvider>()));

            services.AddSingleton<IAuthTokenStore>(sp =>
                new InMemoryAuthTokenStore(sp.GetRequiredService<TimeProvider>()));

            services.AddSingleton<ITwoFactorStore>(sp =>
                new InMemoryTwoFactorStore(sp.GetRequiredService<TimeProvider>()));

            services.AddSingleton<IPasskeyStore>(sp =>
                new InMemoryPasskeyStore(sp.GetRequiredService<TimeProvider>()));

            services.AddSingleton<IPasskeyChallengeStore>(sp =>
                new InMemoryPasskeyChallengeStore(sp.GetRequiredService<TimeProvider>()));

            services.AddSingleton<IXmlRepository, InMemoryDataProtectionKeyRepository>();
        }

        services.AddDataProtection()
            .SetApplicationName(options.ApplicationName);

        services.AddOptions<KeyManagementOptions>()
            .Configure<IXmlRepository>(static (keyManagement, repository) =>
            {
                keyManagement.XmlRepository = repository;
            });

        services.AddSingleton<KernAuthTicketStore>();
        services.AddSingleton<IKernSessionManager>(sp =>
            new KernSessionManager(
                sp.GetRequiredService<IAuthSessionStore>(),
                options,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<IKernRealtimeRevoker>(),
                options.EnableAuditLogging ? sp.GetService<Kern.Core.Audit.IKernAuditLog>() : null));

        services.AddSingleton<IKernApiTokenManager>(sp =>
            new KernApiTokenManager(
                sp.GetRequiredService<IApiTokenStore>(),
                sp.GetRequiredService<TimeProvider>(),
                options.EnableAuditLogging ? sp.GetService<Kern.Core.Audit.IKernAuditLog>() : null));

        services.AddSingleton<IKernAuthTokenManager>(sp =>
            new KernAuthTokenManager(
                sp.GetRequiredService<IAuthTokenStore>(),
                sp.GetRequiredService<IKernSessionManager>(),
                options,
                sp.GetRequiredService<TimeProvider>()));

        services.AddSingleton<IKernTwoFactorManager>(sp =>
            new KernTwoFactorManager(
                sp.GetRequiredService<ITwoFactorStore>(),
                sp.GetRequiredService<IKernSessionManager>(),
                sp.GetRequiredService<IDataProtectionProvider>(),
                options,
                sp.GetRequiredService<TimeProvider>()));

        services.AddSingleton<IKernPasskeyManager>(sp =>
            new KernPasskeyManager(
                sp.GetRequiredService<IPasskeyStore>(),
                sp.GetRequiredService<IPasskeyChallengeStore>(),
                sp.GetRequiredService<IKernSessionManager>(),
                options,
                sp.GetRequiredService<TimeProvider>(),
                sp,
                sp.GetRequiredService<ILoggerFactory>()));

        AuthenticationBuilder authBuilder = services.AddAuthentication(static auth =>
        {
            auth.DefaultScheme = KernAuthDefaults.SmartScheme;
            auth.DefaultAuthenticateScheme = KernAuthDefaults.SmartScheme;
            auth.DefaultChallengeScheme = KernAuthDefaults.SmartScheme;
            auth.DefaultForbidScheme = KernAuthDefaults.SmartScheme;
            auth.DefaultSignInScheme = KernAuthDefaults.AuthenticationScheme;
            auth.DefaultSignOutScheme = KernAuthDefaults.AuthenticationScheme;
        });

        authBuilder.AddPolicyScheme(
            KernAuthDefaults.SmartScheme,
            "Kern Cookie or API Token",
            static policy =>
            {
                policy.ForwardDefaultSelector = static context =>
                    context.Request.Headers.TryGetValue("Authorization", out StringValues headerValues)
                    && headerValues.Count > 0
                        ? KernAuthDefaults.ApiTokenScheme
                        : KernAuthDefaults.AuthenticationScheme;
            });

        authBuilder.AddCookie(KernAuthDefaults.AuthenticationScheme, cookie =>
        {
            cookie.Cookie.Name = options.CookieName;
            cookie.Cookie.HttpOnly = true;
            cookie.Cookie.SameSite = options.SameSite;
            cookie.Cookie.SecurePolicy = options.RequireHttpsCookie
                ? CookieSecurePolicy.Always
                : CookieSecurePolicy.SameAsRequest;
            cookie.ExpireTimeSpan = options.SessionLifetime;
            cookie.SlidingExpiration = options.SlidingExpiration;
            cookie.LoginPath = options.LoginPath;
            cookie.Events.OnRedirectToLogin = ctx => HandleRedirectToLogin(ctx, options);
            cookie.Events.OnRedirectToAccessDenied = ctx => HandleRedirectToAccessDenied(ctx, options);
        });

        authBuilder.AddScheme<KernApiTokenAuthenticationOptions, KernApiTokenAuthenticationHandler>(
            KernAuthDefaults.ApiTokenScheme,
            static _ => { });

        services.AddOptions<CookieAuthenticationOptions>(KernAuthDefaults.AuthenticationScheme)
            .Configure<KernAuthTicketStore, TimeProvider>(static (cookie, ticketStore, timeProvider) =>
            {
                cookie.SessionStore = ticketStore;
                cookie.TimeProvider = timeProvider;
            });

        services.AddOptions<KernApiTokenAuthenticationOptions>(KernAuthDefaults.ApiTokenScheme)
            .Configure<TimeProvider>(static (tokenOptions, timeProvider) =>
            {
                tokenOptions.TimeProvider = timeProvider;
            });

        KernExternalAuthWiring.RegisterProviders(services, authBuilder, options);

        services.AddAuthorization();

        return services;
    }

    public static WebApplication UseKernAuth(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.UseAuthentication();
        app.UseAuthorization();
        return app;
    }

    public static KernOptions AddKernAuthCommands(this KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Commands.Add(new AuthSessionsCommand());
        options.Commands.Add(new AuthRevokeCommand());
        options.Commands.Add(new AuthPruneCommand());
        options.Commands.Add(new AuthTokensCommand());
        options.Commands.Add(new AuthTokenRevokeCommand());
        return options;
    }

    private static Task HandleRedirectToLogin(
        RedirectContext<CookieAuthenticationOptions> context,
        KernAuthOptions options)
    {
        if (IsApiRequest(context.Request.Path, options.ApiPrefix))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        if (IsInertiaRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            context.Response.Headers[KernAuthDefaults.InertiaLocationHeader] = $"{options.LoginPath}?expired=1";
            return Task.CompletedTask;
        }

        string rawTarget = $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
        string returnUrl = KernRedirectValidator.SanitizeReturnUrl(rawTarget, "/");
        string destination = $"{options.LoginPath}?returnUrl={Uri.EscapeDataString(returnUrl)}";
        context.Response.Redirect(destination);
        return Task.CompletedTask;
    }

    private static Task HandleRedirectToAccessDenied(
        RedirectContext<CookieAuthenticationOptions> context,
        KernAuthOptions options)
    {
        if (IsApiRequest(context.Request.Path, options.ApiPrefix) || IsInertiaRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }

    private static bool IsApiRequest(PathString path, string apiPrefix)
    {
        if (string.Equals(apiPrefix, "/", StringComparison.Ordinal))
        {
            return true;
        }

        string normalized = apiPrefix.TrimEnd('/');
        if (normalized.Length == 0)
        {
            return true;
        }

        return path.StartsWithSegments(normalized, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInertiaRequest(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(KernAuthDefaults.InertiaHeader, out StringValues values))
        {
            return false;
        }

        return values.Count == 1 && string.Equals(values[0], "true", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class KernAuthPostgresDataSource(string connectionString) : IDisposable, IAsyncDisposable
    {
        public Npgsql.NpgsqlDataSource DataSource { get; } = Npgsql.NpgsqlDataSource.Create(connectionString);

        public void Dispose() => DataSource.Dispose();

        public ValueTask DisposeAsync() => DataSource.DisposeAsync();
    }
}
