using System.Net;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Health;
using Kern.Core.Locks;
using Kern.Data;
using Kern.Data.Testing;
using Kern.Mail;
using Kern.Mail.Transports;
using Kern.Observability;
using Kern.Playground.Data;
using Kern.RateLimiting;
using Kern.Redis;
using Kern.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class ReadinessAndDoctorTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _secretPassword = "SuperSecretDbPassword987!";
    private const string _secretBearer = "eyJhbGciOiJIUzI1NiJ9.SuperSecretPayload.Sig";
    private const string _secretApiKey = "re_test_secret_api_key_99999";
    private const string _secretHex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string _secretEmail = "private.operator@example.com";

    private static readonly Uri _upUri = new("/up", UriKind.Relative);
    private static readonly Uri _readyUri = new("/ready", UriKind.Relative);
    private static readonly string[] _doctorArgs = ["doctor"];
    private static readonly string[] _doctorJsonArgs = ["doctor", "--json"];

    [Fact]
    public void Defaults_ExcludeReadyAlongsideUpInObservabilityAndRateLimiting()
    {
        KernObservabilityOptions otel = new();
        KernRateLimitingOptions rateLimit = new();

        Assert.Contains("/up", otel.ExcludedPaths);
        Assert.Contains("/ready", otel.ExcludedPaths);
        Assert.Contains("/up", rateLimit.ExcludedPaths);
        Assert.Contains("/ready", rateLimit.ExcludedPaths);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ready")]
    [InlineData("/ready check")]
    public void Validate_RejectsInvalidReadinessPath(string badPath)
    {
        KernOptions options = new() { ReadinessPath = badPath };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernStartupValidator.Validate(options));
        Assert.Contains(ex.Errors, static e => e.Contains("ReadinessPath", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_RejectsSameHealthAndReadinessPath_AndCollidingDoctorCommand()
    {
        KernOptions options = new()
        {
            HealthPath = "/health",
            ReadinessPath = "/HEALTH",
        };
        options.Commands.Add(new StubDoctorNameCommand());

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernStartupValidator.Validate(options));
        Assert.Contains(ex.Errors, static e => e.Contains("must differ from HealthPath", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("'doctor'", StringComparison.Ordinal) && e.Contains("built-in", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("web")]
    [InlineData("worker")]
    public async Task ReadinessEndpoint_MappedOnAllRoles_AndUpStaysHealthyWhenReadyFails(string role)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = CreateTestAppOptions(services =>
        {
            services.AddHealthChecks()
                .AddCheck("failing_dep", static () => HealthCheckResult.Unhealthy("dependency offline"), tags: [KernHealthTags.Ready]);
        });

        await using WebApplication app = KernApp.Build(["--role", role], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage live = await client.GetAsync(_upUri, ct);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("Healthy", await live.Content.ReadAsStringAsync(ct));

        using HttpResponseMessage ready = await client.GetAsync(_readyUri, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("no-store, no-cache", ready.Headers.CacheControl?.ToString());

        using JsonDocument doc = JsonDocument.Parse(await ready.Content.ReadAsStringAsync(ct));
        Assert.Equal("Unhealthy", doc.RootElement.GetProperty("status").GetString());
        JsonElement check = Assert.Single(doc.RootElement.GetProperty("checks").EnumerateArray());
        Assert.Equal("failing_dep", check.GetProperty("name").GetString());
        Assert.Equal("Unhealthy", check.GetProperty("status").GetString());
        Assert.True(check.GetProperty("durationMs").GetDouble() >= 0);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task ReadinessEndpoint_NullReadinessPath_DisablesEndpoint()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = CreateTestAppOptions();
        options.ReadinessPath = null;

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage live = await client.GetAsync(_upUri, ct);
        using HttpResponseMessage ready = await client.GetAsync(_readyUri, ct);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, ready.StatusCode);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task ReadinessEndpoint_DegradedCheckReturns200()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = CreateTestAppOptions(services =>
        {
            services.AddHealthChecks()
                .AddCheck("degraded_dep", static () => HealthCheckResult.Degraded("warming up"), tags: [KernHealthTags.Ready]);
        });

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage ready = await client.GetAsync(_readyUri, ct);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await ready.Content.ReadAsStringAsync(ct));
        Assert.Equal("Degraded", doc.RootElement.GetProperty("status").GetString());

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task ReadinessEndpoint_PendingMigrationsFailsThenPassesAfterMigrate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string adminConnectionString = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL")
            ?? _defaultPostgresConnectionString;

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            adminConnectionString,
            cancellationToken: ct);

        KernOptions options = CreateTestAppOptions(services =>
        {
            services.AddKernPostgres<PlaygroundDbContext>(postgres =>
            {
                postgres.ConnectionString = database.ConnectionString;
                postgres.MaxRetryCount = 0;
            });
        });

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();

        // Before migrations: /up stays 200 while /ready returns 503 with pending migration count.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_upUri, ct)).StatusCode);
        using HttpResponseMessage beforeReady = await client.GetAsync(_readyUri, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, beforeReady.StatusCode);
        string beforeJson = await beforeReady.Content.ReadAsStringAsync(ct);
        Assert.Contains("postgres_migrations", beforeJson, StringComparison.Ordinal);
        Assert.Contains("pending EF Core migration(s). Run db:migrate.", beforeJson, StringComparison.Ordinal);

        // Apply migrations via built-in command and verify /ready turns 200 Healthy.
        using TestConsole migrateConsole = CreateConsole();
        KernOptions migrateOptions = CreateTestAppOptions(services =>
        {
            services.AddKernPostgres<PlaygroundDbContext>(postgres =>
            {
                postgres.ConnectionString = database.ConnectionString;
                postgres.MaxRetryCount = 0;
            });
        }, migrateConsole);
        migrateOptions.AddKernDatabaseCommands<PlaygroundDbContext>();
        Assert.Equal(0, await KernApp.RunAsync(["db:migrate"], migrateOptions, ct));

        using HttpResponseMessage afterReady = await client.GetAsync(_readyUri, ct);
        Assert.Equal(HttpStatusCode.OK, afterReady.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await afterReady.Content.ReadAsStringAsync(ct));
        Assert.Equal("Healthy", doc.RootElement.GetProperty("status").GetString());

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task ReadinessEndpoint_UnreachableRedis_Returns503WhileUpStays200()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = CreateTestAppOptions(services =>
        {
            services.AddKernRedis(redis =>
            {
                redis.ConnectionString = $"127.0.0.1:1,password={_secretPassword},abortConnect=false,connectTimeout=500,syncTimeout=500";
                redis.UseRealtime = false;
                redis.UseCache = false;
                redis.UseRateLimiting = false;
                redis.UseAuthSessions = false;
                redis.UseLocks = false;
                redis.UseIdempotency = false;
            });
        });

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_upUri, ct)).StatusCode);

        using HttpResponseMessage ready = await client.GetAsync(_readyUri, ct);
        string body = await ready.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Contains("kern_redis", body, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretPassword, body, StringComparison.Ordinal);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task ReadinessEndpoint_FailingStorage_Returns503WithoutLeakingSecrets()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = CreateTestAppOptions(services =>
        {
            services.AddKernStorage(static storage =>
            {
                storage.SigningSecret = "0123456789abcdef0123456789abcdef";
                storage.UseInMemory();
            });
            services.AddSingleton<IKernStorage>(new FailingStorage(_secretPassword));
        });

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_upUri, ct)).StatusCode);

        using HttpResponseMessage ready = await client.GetAsync(_readyUri, ct);
        string body = await ready.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Contains("kern_storage", body, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretPassword, body, StringComparison.Ordinal);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task ReadinessEndpoint_FailingMailTransport_Returns503WithoutLeakingSecrets()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        InMemoryMailTransport transport = new();
        transport.SetHealthCheckFailure(new InvalidOperationException($"SMTP rejected {_secretEmail} with key {_secretApiKey}"));

        KernOptions options = CreateTestAppOptions(services =>
        {
            services.AddKernMail(mail =>
            {
                mail.DefaultFrom = new KernMailAddress("noreply@example.com");
                mail.TransportFactory = _ => transport;
            });
        });

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(_upUri, ct)).StatusCode);

        using HttpResponseMessage failingReady = await client.GetAsync(_readyUri, ct);
        string failingBody = await failingReady.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failingReady.StatusCode);
        Assert.Contains("kern_mail", failingBody, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretEmail, failingBody, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretApiKey, failingBody, StringComparison.Ordinal);

        transport.SetHealthCheckFailure(null);
        using HttpResponseMessage healthyReady = await client.GetAsync(_readyUri, ct);
        Assert.Equal(HttpStatusCode.OK, healthyReady.StatusCode);

        await app.StopAsync(ct);
    }

    [Fact]
    public void Redactor_StripsPasswordsTokensUrlsApiKeysHexAndEmails()
    {
        string raw =
            $"Host=db;Password={_secretPassword}; scenario=realtime-fanout " +
            $"key={_secretApiKey} aws=AKIAIOSFODNN7EXAMPLE mail={_secretEmail} hex={_secretHex} " +
            $"https://alice:{_secretPassword}@internal.example/api " +
            $"Authorization: Bearer {_secretBearer}";

        string redacted = KernDoctorRedactor.Redact(raw, maxLength: 0);

        Assert.DoesNotContain(_secretPassword, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretBearer, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretApiKey, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretEmail, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretHex, redacted, StringComparison.Ordinal);
        Assert.Contains("scenario=realtime-fanout", redacted, StringComparison.Ordinal);
        Assert.Contains(KernDoctorRedactor.RedactedPlaceholder, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoctorCommand_TableAndJson_Returns0WhenHealthyAnd1WhenUnhealthy_WithRedaction()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secretLeak =
            $"Password={_secretPassword} Bearer {_secretBearer} {_secretApiKey} {_secretEmail}";

        using (TestConsole tableConsole = CreateConsole())
        {
            KernOptions options = CreateTestAppOptions(services =>
            {
                services.AddHealthChecks()
                    .AddCheck("safe_dep", static () => HealthCheckResult.Healthy("ok"), tags: [KernHealthTags.Ready]);
            }, tableConsole);

            int exitCode = await KernApp.RunAsync(_doctorArgs, options, ct);
            Assert.Equal(0, exitCode);
            Assert.Contains("safe_dep", tableConsole.Output, StringComparison.Ordinal);
            Assert.Contains("Overall: Healthy", tableConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole jsonConsole = CreateConsole())
        {
            KernOptions options = CreateTestAppOptions(services =>
            {
                services.AddHealthChecks()
                    .AddCheck("leaky_dep", () => HealthCheckResult.Unhealthy(secretLeak), tags: [KernHealthTags.Ready]);
                services.AddSingleton<IKernDoctorCheck>(new ThrowingDoctorCheck(_secretPassword));
            }, jsonConsole);

            int exitCode = await KernApp.RunAsync(_doctorJsonArgs, options, ct);
            Assert.Equal(1, exitCode);

            string output = jsonConsole.Output;
            Assert.DoesNotContain(_secretPassword, output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretBearer, output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretApiKey, output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretEmail, output, StringComparison.Ordinal);

            using JsonDocument doc = JsonDocument.Parse(output);
            Assert.Equal("Unhealthy", doc.RootElement.GetProperty("status").GetString());
            Assert.Contains(
                doc.RootElement.GetProperty("checks").EnumerateArray(),
                static c => string.Equals(c.GetProperty("name").GetString(), "custom:throwing", StringComparison.Ordinal)
                    && string.Equals(c.GetProperty("status").GetString(), "Unhealthy", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task DoctorCommand_ProductionInMemoryDrivers_ReportsDegradedAndExits0()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using TestConsole console = CreateConsole();
        KernOptions options = CreateTestAppOptions(services =>
        {
            services.AddSingleton<ILockStore, InMemoryLockStore>();
            services.AddKernMail(static mail => mail.DefaultFrom = new KernMailAddress("noreply@example.com"));
            services.AddKernStorage(static storage =>
            {
                storage.SigningSecret = "0123456789abcdef0123456789abcdef";
                storage.UseInMemory();
            });
        }, console);
        options.ShutdownTimeout = TimeSpan.Zero;
        options.ConfigureBuilder = static builder => builder.Environment.EnvironmentName = Environments.Production;

        int exitCode = await KernApp.RunAsync(_doctorJsonArgs, options, ct);
        Assert.Equal(0, exitCode);

        using JsonDocument doc = JsonDocument.Parse(console.Output);
        Assert.Equal("Degraded", doc.RootElement.GetProperty("status").GetString());
        JsonElement[] degraded = [.. doc.RootElement.GetProperty("checks").EnumerateArray()
            .Where(static c => string.Equals(c.GetProperty("status").GetString(), "Degraded", StringComparison.Ordinal))];
        Assert.Contains(degraded, static c => string.Equals(c.GetProperty("name").GetString(), "config:core_stores", StringComparison.Ordinal));
        Assert.Contains(degraded, static c => string.Equals(c.GetProperty("name").GetString(), "config:mail_transport", StringComparison.Ordinal));
        Assert.Contains(degraded, static c => string.Equals(c.GetProperty("name").GetString(), "config:storage_driver", StringComparison.Ordinal));
        Assert.Contains(degraded, static c => string.Equals(c.GetProperty("name").GetString(), "config:shutdown_timeout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DoctorCommand_BadArguments_ExitOne()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string[][] badArgSets =
        [
            [""],
            ["   "],
            ["--unknown"],
            ["--json", "--json"],
            ["positional"],
            [new string('x', 129)],
        ];

        foreach (string[] args in badArgSets)
        {
            using TestConsole console = CreateConsole();
            int exitCode = await KernApp.RunAsync(["doctor", .. args], CreateTestAppOptions(console: console), ct);
            Assert.Equal(1, exitCode);
        }
    }

    private static KernOptions CreateTestAppOptions(
        Action<IServiceCollection>? configureServices = null,
        TestConsole? console = null) =>
        new()
        {
            AppName = "Kern Readiness Tests",
            HealthPath = "/up",
            ReadinessPath = "/ready",
            EnableStaticAssets = false,
            Console = console,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = configureServices,
        };

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(160);
        return console;
    }

    private sealed class StubDoctorNameCommand : IKernCommand
    {
        public string Name => "doctor";

        public string Description => "Colliding command";

        public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }

    private sealed class ThrowingDoctorCheck(string secret) : IKernDoctorCheck
    {
        public string Name => "custom:throwing";

        public Task<HealthCheckResult> CheckAsync(KernDoctorContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException($"Boom with password={secret}");
    }

    private sealed class FailingStorage(string secret) : IKernStorage
    {
        public string DriverName => "s3";

        public Task<StorageObjectMetadata> PutAsync(string key, Stream content, StoragePutOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<StorageObjectMetadata?> GetMetadataAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<StorageSignedUrl> CreateSignedDownloadUrlAsync(string key, StorageSignedUrlOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<StorageSignedUrl> CreateSignedUploadUrlAsync(string key, StorageSignedUrlOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CheckHealthAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException($"S3 unreachable password={secret}");
    }
}
