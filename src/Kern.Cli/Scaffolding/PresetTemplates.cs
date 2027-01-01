using System.Text;

namespace Kern.Cli.Scaffolding;

internal static class PresetTemplates
{
    public static string BuildPackageReferences(ScaffoldFeatures features, string packageVersion)
    {
        StringBuilder builder = new();

        if (features.Postgres)
        {
            AppendPackageReference(builder, "Kern.Data", packageVersion);
        }

        if (features.Jobs)
        {
            AppendPackageReference(builder, "Kern.Jobs", packageVersion);
        }

        if (features.Auth)
        {
            AppendPackageReference(builder, "Kern.Auth", packageVersion);
        }

        if (features.Realtime)
        {
            AppendPackageReference(builder, "Kern.Realtime", packageVersion);
        }

        if (features.AI)
        {
            AppendPackageReference(builder, "Kern.AI", packageVersion);
        }

        if (features.Redis)
        {
            AppendPackageReference(builder, "Kern.Redis", packageVersion);
        }

        if (features.Storage)
        {
            AppendPackageReference(builder, "Kern.Storage", packageVersion);
        }

        if (features.Mail)
        {
            AppendPackageReference(builder, "Kern.Mail", packageVersion);
        }

        if (features.Admin)
        {
            AppendPackageReference(builder, "Kern.Admin", packageVersion);
        }

        return builder.ToString();
    }

    public static string BuildAppOptionsUsings(
        string rootNamespace,
        ScaffoldFeatures features,
        bool includeInertia)
    {
        SortedSet<string> usings = new(StringComparer.Ordinal);

        if (features.Realtime)
        {
            usings.Add("System.Security.Claims");
        }

        if (features.Storage)
        {
            usings.Add("System.Security.Cryptography");
        }

        if (features.Admin)
        {
            usings.Add("Kern.Admin");
        }

        usings.Add("Kern.Core");
        usings.Add("Kern.Verify");

        if (features.AI)
        {
            usings.Add("Kern.AI");
        }

        if (features.Auth)
        {
            usings.Add("Kern.Auth");
        }

        if (features.Postgres)
        {
            usings.Add("Kern.Data");
        }

        if (includeInertia)
        {
            usings.Add("Kern.Inertia");
        }

        if (features.Jobs)
        {
            usings.Add("Kern.Jobs");
        }

        if (features.Mail)
        {
            usings.Add("Kern.Mail");
        }

        if (features.Realtime)
        {
            usings.Add("Kern.Realtime");
        }

        if (features.Redis)
        {
            usings.Add("Kern.Redis");
        }

        if (features.Storage)
        {
            usings.Add("Kern.Storage");
        }

        if (features.Postgres)
        {
            usings.Add($"{rootNamespace}.Data");
        }

        if (features.Jobs)
        {
            usings.Add($"{rootNamespace}.Jobs");
        }

        usings.Add($"{rootNamespace}.Routes");

        if (features.AI)
        {
            usings.Add($"{rootNamespace}.Services");
        }

        if (features.HasAny)
        {
            usings.Add("Microsoft.Extensions.DependencyInjection");
        }

        return FormatUsings(usings);
    }

    public static string BuildConfigureServicesStatements(ScaffoldFeatures features)
    {
        if (!features.Admin)
        {
            return "                services.AddValidation();";
        }

        return """
                            services.AddValidation();
                            services.AddAuthorizationBuilder()
                                .AddPolicy("KernAdmin", static policy => policy.RequireRole("Admin"));
            """;
    }

    public static string BuildDatabaseUrlSetup(ScaffoldFeatures features)
    {
        StringBuilder builder = new();

        if (features.NeedsDatabaseUrl)
        {
            builder.Append("""
                        string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
                        if (string.IsNullOrWhiteSpace(databaseUrl))
                        {
                            databaseUrl = null;
                        }

                """);
        }

        if (features.Redis)
        {
            builder.Append("""
                        string? redisUrl = Environment.GetEnvironmentVariable("REDIS_URL");
                        if (string.IsNullOrWhiteSpace(redisUrl))
                        {
                            redisUrl = null;
                        }

                """);
        }

        return builder.Length == 0 ? string.Empty : builder + "\n";
    }

    public static string BuildPackageWiring(ScaffoldFeatures features)
    {
        List<string> blocks = [];

        if (features.Postgres)
        {
            blocks.Add("""
                    if (databaseUrl is not null)
                    {
                        options.Packages.Add(new KernPostgresPackage<AppDbContext>(
                            postgres => postgres.ConnectionString = databaseUrl));
                    }
            """);
        }

        if (features.Jobs)
        {
            blocks.Add("""
                    options.Packages.Add(new KernJobsPackage(jobs =>
                    {
                        jobs.PostgresConnectionString = databaseUrl;
                        jobs.RegisterJob<WelcomeJob, WelcomeJobHandler>(name: "app.welcome");
                    }));
            """);
        }

        if (features.Mail)
        {
            blocks.Add("""
                    options.Packages.Add(new KernMailPackage(static mail =>
                    {
                        mail.DefaultFrom = new KernMailAddress("noreply@example.local", AppName);
                    }));
            """);
        }

        if (features.Auth)
        {
            blocks.Add("""
                    // Register auth before realtime and Inertia so HttpContext.User is populated before hub auth and shared props run.
                    options.Packages.Add(new KernAuthPackage(auth =>
                    {
                        auth.PostgresConnectionString = databaseUrl;
                        auth.ApplicationName = AppName;
                    }));
            """);
        }

        if (features.Realtime)
        {
            blocks.Add("""
                    options.Packages.Add(new KernRealtimePackage(realtime =>
                    {
                        realtime.PostgresConnectionString = databaseUrl;
                        realtime.AddPublicChannel("updates");
                        realtime.AddChannel(
                            "users:{userId}",
                            static (ctx, _) => ValueTask.FromResult(
                                ctx.User.Identity?.IsAuthenticated == true &&
                                string.Equals(
                                    ctx.User.FindFirstValue(ClaimTypes.NameIdentifier),
                                    ctx.Parameters["userId"],
                                    StringComparison.Ordinal)));
                    }));
            """);
        }

        if (features.AI)
        {
            blocks.Add("""
                    options.Packages.Add(new KernAIPackage(ai =>
                    {
                        ai.PostgresConnectionString = databaseUrl;
                        ai.ChatClientFactory = static _ => new StarterChatClient();
                    }));
            """);
        }

        if (features.Storage)
        {
            blocks.Add("""
                    options.Packages.Add(new KernStoragePackage(storage =>
                    {
                        storage.PostgresConnectionString = databaseUrl;
                        string? signingSecret = Environment.GetEnvironmentVariable("STORAGE_SIGNING_SECRET");
                        storage.SigningSecret = !string.IsNullOrWhiteSpace(signingSecret)
                            ? signingSecret
                            : Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                        storage.UseInMemory();
                    }));
            """);
        }

        if (features.Redis)
        {
            blocks.Add("""
                    if (redisUrl is not null)
                    {
                        options.Packages.Add(new KernRedisPackage(redis =>
                        {
                            redis.ConnectionString = redisUrl;
                        }));
                    }
            """);
        }

        if (features.Admin)
        {
            blocks.Add("""
                    options.Packages.Add(new KernAdminPackage(static admin =>
                    {
                        admin.AuthorizationPolicy = "KernAdmin";
                        admin.Title = $"{AppName} Admin";
                    }));
            """);
        }

        return blocks.Count == 0 ? string.Empty : string.Join("\n\n", blocks) + "\n\n";
    }

    public static string BuildApiRoutesCs(string rootNamespace, ScaffoldFeatures features)
    {
        if (!features.Auth)
        {
            return $$"""
                namespace {{rootNamespace}}.Routes;

                public static class ApiRoutes
                {
                    public static void Map(IEndpointRouteBuilder endpoints)
                    {
                        ArgumentNullException.ThrowIfNull(endpoints);

                        endpoints.MapGet("/ping", static () => "pong")
                            .WithName("api.ping");
                    }
                }

                """;
        }

        return $$"""
            using {{rootNamespace}}.Handlers.Auth;

            namespace {{rootNamespace}}.Routes;

            public static class ApiRoutes
            {
                public static void Map(IEndpointRouteBuilder endpoints)
                {
                    ArgumentNullException.ThrowIfNull(endpoints);

                    endpoints.MapGet("/ping", static () => "pong")
                        .WithName("api.ping");

                    endpoints.MapGet("/auth/me", AuthHandler.Me)
                        .RequireAuthorization()
                        .WithName("api.auth.me");
                }
            }

            """;
    }

    public static void AddPresetFiles(
        Dictionary<string, string> files,
        string rootNamespace,
        ScaffoldFeatures features)
    {
        if (features.Postgres)
        {
            files["Data/AppDbContext.cs"] = AppDbContextCs(rootNamespace);
        }

        if (features.Jobs)
        {
            files["Jobs/WelcomeJob.cs"] = WelcomeJobCs(rootNamespace);
        }

        if (features.Auth)
        {
            files["Handlers/Auth/AuthHandler.cs"] = AuthHandlerCs(rootNamespace);
        }

        if (features.AI)
        {
            files["Services/StarterChatClient.cs"] = StarterChatClientCs(rootNamespace);
        }
    }

    private static string AppDbContextCs(string rootNamespace) =>
        $$"""
        using Microsoft.EntityFrameworkCore;

        namespace {{rootNamespace}}.Data;

        /// <summary>
        /// Application EF Core database context for PostgreSQL persistence.
        /// </summary>
        public sealed class AppDbContext : DbContext
        {
            public AppDbContext(DbContextOptions<AppDbContext> options)
                : base(options)
            {
            }
        }

        """;

    private static string WelcomeJobCs(string rootNamespace) =>
        $$"""
        using Kern.Jobs;
        using Microsoft.Extensions.Logging;

        namespace {{rootNamespace}}.Jobs;

        /// <summary>
        /// Starter durable background job enqueued when welcoming a new user.
        /// </summary>
        public sealed record WelcomeJob(string Recipient) : IKernJob;

        public sealed partial class WelcomeJobHandler : IKernJobHandler<WelcomeJob>
        {
            private readonly ILogger<WelcomeJobHandler> _logger;

            public WelcomeJobHandler(ILogger<WelcomeJobHandler> logger)
            {
                ArgumentNullException.ThrowIfNull(logger);
                _logger = logger;
            }

            public Task HandleAsync(WelcomeJob job, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(job);
                cancellationToken.ThrowIfCancellationRequested();

                LogWelcomeProcessed(_logger, job.Recipient);
                return Task.CompletedTask;
            }

            [LoggerMessage(Level = LogLevel.Information, Message = "Processed welcome job for {Recipient}.")]
            private static partial void LogWelcomeProcessed(ILogger logger, string recipient);
        }

        """;

    private static string AuthHandlerCs(string rootNamespace) =>
        $$"""
        using System.Security.Claims;
        using Microsoft.AspNetCore.Http;

        namespace {{rootNamespace}}.Handlers.Auth;

        /// <summary>
        /// Starter authentication endpoint handlers.
        /// </summary>
        public static class AuthHandler
        {
            public static IResult Me(ClaimsPrincipal user)
            {
                ArgumentNullException.ThrowIfNull(user);

                string? id = user.FindFirstValue(ClaimTypes.NameIdentifier);
                string? name = user.Identity?.Name;
                string[] roles = [.. user.FindAll(ClaimTypes.Role).Select(static claim => claim.Value)];

                return Results.Ok(new { id, name, roles });
            }
        }

        """;

    private static string StarterChatClientCs(string rootNamespace) =>
        $$"""
        using System.Runtime.CompilerServices;
        using Microsoft.Extensions.AI;

        namespace {{rootNamespace}}.Services;

        /// <summary>
        /// Deterministic zero-key <see cref="IChatClient"/> starter stub so the app runs locally without external API keys.
        /// Replace this registration in <c>Bootstrap/AppOptions.cs</c> with your production model provider.
        /// </summary>
        public sealed class StarterChatClient : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                ArgumentNullException.ThrowIfNull(messages);
                cancellationToken.ThrowIfCancellationRequested();

                string? prompt = messages.LastOrDefault(static m => m.Role == ChatRole.User)?.Text;
                string reply = string.IsNullOrWhiteSpace(prompt)
                    ? "Hello from StarterChatClient."
                    : $"StarterChatClient received: {prompt}";

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                ChatResponse response = await GetResponseAsync(messages, options, cancellationToken);
                foreach (ChatResponseUpdate update in response.ToChatResponseUpdates())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return update;
                }
            }

            public object? GetService(Type serviceType, object? serviceKey = null) =>
                serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

            public void Dispose()
            {
            }
        }

        """;

    private static void AppendPackageReference(StringBuilder builder, string packageId, string version)
    {
        builder.Append("    <PackageReference Include=\"");
        builder.Append(packageId);
        builder.Append("\" Version=\"");
        builder.Append(version);
        builder.AppendLine("\" />");
    }

    private static string FormatUsings(SortedSet<string> usings)
    {
        IEnumerable<string> ordered = usings
            .OrderBy(static ns => ns.StartsWith("System", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(static ns => ns, StringComparer.Ordinal);

        return string.Join('\n', ordered.Select(static ns => $"using {ns};"));
    }
}
