using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Core;
using Kern.Data.Testing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class AuthDataProtectionAndValidationTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _inMemoryRepo = "in-memory";
    private const string _postgresRepo = "postgres";
    private const string _secretPassword = "s3cr3t-pw!";
    private const string _secretHashSentinel = "SECRET_KEY_HASH_SENTINEL_7731";
    private const string _secretTicketSentinel = "SECRET_TICKET_BYTES_SENTINEL_9914";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] _defaultTicket = Encoding.UTF8.GetBytes(_secretTicketSentinel);
    private static readonly string[] _sessionsArgs = ["auth:sessions"];
    private static readonly string[] _sessionsFilterArgs = ["auth:sessions", "--user", "alice", "--limit", "1"];
    private static readonly string[] _sessionsEqualsArgs = ["auth:sessions", "--user=alice", "--limit=2"];
    private static readonly string[] _revokeBobArgs = ["auth:revoke", "--user", "bob"];
    private static readonly string[] _pruneArgs = ["auth:prune"];
    private static readonly string[] _pruneExtraArgs = ["auth:prune", "--unexpected"];

    [Theory]
    [InlineData(_inMemoryRepo)]
    [InlineData(_postgresRepo)]
    public async Task XmlRepository_StoresAndRetrievesMultipleElements(string repoKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using RepositoryHarness harness = await CreateRepositoryAsync(repoKind, ct);
        IXmlRepository repository = harness.Repository;

        Assert.Empty(repository.GetAllElements());

        XElement first = new("key", new XAttribute("id", "key-1"), new XElement("secret", "alpha"));
        XElement second = new("key", new XAttribute("id", "key-2"), new XElement("secret", "beta"));

        repository.StoreElement(first, "friendly-1");
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(5));
        repository.StoreElement(second, "friendly-2");

        IReadOnlyCollection<XElement> elements = repository.GetAllElements();
        Assert.Equal(2, elements.Count);
        Assert.Contains(elements, static el => string.Equals(el.Attribute("id")?.Value, "key-1", StringComparison.Ordinal));
        Assert.Contains(elements, static el => string.Equals(el.Attribute("id")?.Value, "key-2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(_inMemoryRepo)]
    [InlineData(_postgresRepo)]
    public async Task XmlRepository_UpsertsElementWithSameFriendlyName(string repoKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using RepositoryHarness harness = await CreateRepositoryAsync(repoKind, ct);
        IXmlRepository repository = harness.Repository;

        XElement initial = new("key", new XAttribute("id", "key-1"), new XElement("value", "v1"));
        XElement replacement = new("key", new XAttribute("id", "key-1"), new XElement("value", "v2"));

        repository.StoreElement(initial, "shared-key");
        repository.StoreElement(replacement, "shared-key");

        XElement stored = Assert.Single(repository.GetAllElements());
        Assert.Equal("v2", stored.Element("value")?.Value);
    }

    [Theory]
    [InlineData(_inMemoryRepo)]
    [InlineData(_postgresRepo)]
    public async Task XmlRepository_BlankFriendlyNameGeneratesUniqueKeys(string repoKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using RepositoryHarness harness = await CreateRepositoryAsync(repoKind, ct);
        IXmlRepository repository = harness.Repository;

        repository.StoreElement(new XElement("key", new XAttribute("id", "blank-1")), "");
        repository.StoreElement(new XElement("key", new XAttribute("id", "blank-2")), "   ");

        IReadOnlyCollection<XElement> elements = repository.GetAllElements();
        Assert.Equal(2, elements.Count);
        Assert.Contains(elements, static el => string.Equals(el.Attribute("id")?.Value, "blank-1", StringComparison.Ordinal));
        Assert.Contains(elements, static el => string.Equals(el.Attribute("id")?.Value, "blank-2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(_inMemoryRepo)]
    [InlineData(_postgresRepo)]
    public async Task XmlRepository_DefensivelyClonesOnStoreAndRead(string repoKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using RepositoryHarness harness = await CreateRepositoryAsync(repoKind, ct);
        IXmlRepository repository = harness.Repository;

        XElement original = new("key", new XAttribute("id", "clone-test"), new XElement("payload", "clean"));
        repository.StoreElement(original, "clone-key");

        original.SetElementValue("payload", "mutated-after-store");

        XElement firstRead = Assert.Single(repository.GetAllElements());
        Assert.Equal("clean", firstRead.Element("payload")?.Value);

        firstRead.SetElementValue("payload", "mutated-after-read");

        XElement secondRead = Assert.Single(repository.GetAllElements());
        Assert.Equal("clean", secondRead.Element("payload")?.Value);
    }

    [Fact]
    public async Task DataProtection_CrossNodePostgresRoundTrip_Succeeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        ServiceCollection node1Services = new();
        node1Services.AddKernAuth(options =>
        {
            options.PostgresConnectionString = database.ConnectionString;
            options.ApplicationName = "TestApp";
        });

        ServiceCollection node2Services = new();
        node2Services.AddKernAuth(options =>
        {
            options.PostgresConnectionString = database.ConnectionString;
            options.ApplicationName = "TestApp";
        });

        await using ServiceProvider node1 = node1Services.BuildServiceProvider();
        await using ServiceProvider node2 = node2Services.BuildServiceProvider();

        const string plaintext = "cross-node-protected-payload";
        IDataProtector protector1 = node1.GetRequiredService<IDataProtectionProvider>().CreateProtector("purpose");
        IDataProtector protector2 = node2.GetRequiredService<IDataProtectionProvider>().CreateProtector("purpose");

        string ciphertext = protector1.Protect(plaintext);
        Assert.NotEqual(plaintext, ciphertext);
        Assert.Equal(plaintext, protector2.Unprotect(ciphertext));
    }

    [Fact]
    public void Validator_AcceptsValidDefaultsAndRootApiPrefix()
    {
        KernAuthOptions defaults = new();
        KernAuthValidator.Validate(defaults);

        KernAuthOptions rootApi = new()
        {
            ApiPrefix = "/",
            LoginPath = "/signin",
            CookieName = "Kern.Session_1-v2",
            SameSite = SameSiteMode.Strict,
        };
        KernAuthValidator.Validate(rootApi);
    }

    [Fact]
    public void Validator_CollectsAllStartupErrorsWithoutLeakingSecrets()
    {
        KernAuthOptions options = new()
        {
            ApplicationName = "   ",
            CookieName = "bad cookie name!",
            LoginPath = "login",
            ApiPrefix = "api?query=1",
            SessionLifetime = TimeSpan.Zero,
            SameSite = (SameSiteMode)999,
            PostgresConnectionString = $"Host=127.0.0.1;Password={_secretPassword};InvalidSyntaxNoEquals",
        };

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernAuthValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("ApplicationName", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("CookieName", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("LoginPath", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ApiPrefix", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("SessionLifetime", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("SameSite", StringComparison.Ordinal));
        Assert.Contains(
            exception.Errors,
            static e => e.Contains("ConnectionString is not a valid Npgsql connection string", StringComparison.Ordinal));

        Assert.DoesNotContain(_secretPassword, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(exception.Errors, static e => e.Contains(_secretPassword, StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_RejectsRootLoginPathWhitespaceConnectionStringAndControlChars()
    {
        KernAuthOptions options = new()
        {
            LoginPath = "/",
            ApiPrefix = "/api\r\n#fragment",
            SessionLifetime = TimeSpan.FromMinutes(-1),
            PostgresConnectionString = "   ",
        };

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernAuthValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("LoginPath", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ApiPrefix", StringComparison.Ordinal) && e.Contains("control characters", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("ApiPrefix", StringComparison.Ordinal) && e.Contains('#', StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("SessionLifetime", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("PostgresConnectionString", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/tasks")]
    [InlineData("/tasks?page=2#top")]
    public void RedirectValidator_AllowsSafeLocalPaths(string candidate)
    {
        Assert.True(KernRedirectValidator.IsSafeLocalUrl(candidate));
        Assert.Equal(candidate, KernRedirectValidator.SanitizeReturnUrl(candidate, "/fallback"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("login")]
    [InlineData("//evil.com")]
    [InlineData("/\\evil.com")]
    [InlineData("https://evil.com")]
    [InlineData("http://evil.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/ok\r\nSet-Cookie:x")]
    public void RedirectValidator_RejectsUnsafeTargets(string? candidate)
    {
        Assert.False(KernRedirectValidator.IsSafeLocalUrl(candidate));
        Assert.Equal("/fallback", KernRedirectValidator.SanitizeReturnUrl(candidate, "/fallback"));
        Assert.Equal("/", KernRedirectValidator.SanitizeReturnUrl(candidate));
    }

    [Fact]
    public async Task SessionsCommand_ListsFiltersAndNeverLeaksSecrets()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryAuthSessionStore store = new(clock);

        using (TestConsole emptyConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _sessionsArgs,
                CreateCommandOptions(clock, emptyConsole, store),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains("No active auth sessions found.", emptyConsole.Output, StringComparison.Ordinal);
        }

        Guid aliceOldId = Guid.CreateVersion7();
        Guid bobId = Guid.CreateVersion7();
        Guid aliceNewId = Guid.CreateVersion7();
        Guid expiredId = Guid.CreateVersion7();

        await store.CreateAsync(aliceOldId, $"{_secretHashSentinel}-1", "alice", _defaultTicket, _fixedNow.AddHours(2), ct);
        clock.Advance(TimeSpan.FromSeconds(5));
        await store.CreateAsync(bobId, $"{_secretHashSentinel}-2", "bob", _defaultTicket, _fixedNow.AddHours(2), ct);
        clock.Advance(TimeSpan.FromSeconds(5));
        await store.CreateAsync(aliceNewId, $"{_secretHashSentinel}-3", "alice", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(expiredId, $"{_secretHashSentinel}-4", "alice", _defaultTicket, _fixedNow.AddSeconds(1), ct);
        clock.Advance(TimeSpan.FromSeconds(2));

        using (TestConsole filteredConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _sessionsFilterArgs,
                CreateCommandOptions(clock, filteredConsole, store),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains(aliceNewId.ToString("D", CultureInfo.InvariantCulture), filteredConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(aliceOldId.ToString("D", CultureInfo.InvariantCulture), filteredConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(bobId.ToString("D", CultureInfo.InvariantCulture), filteredConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(expiredId.ToString("D", CultureInfo.InvariantCulture), filteredConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretHashSentinel, filteredConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretTicketSentinel, filteredConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole equalsConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _sessionsEqualsArgs,
                CreateCommandOptions(clock, equalsConsole, store),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains(aliceNewId.ToString("D", CultureInfo.InvariantCulture), equalsConsole.Output, StringComparison.Ordinal);
            Assert.Contains(aliceOldId.ToString("D", CultureInfo.InvariantCulture), equalsConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(bobId.ToString("D", CultureInfo.InvariantCulture), equalsConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretHashSentinel, equalsConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(_secretTicketSentinel, equalsConsole.Output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("--limit", "0")]
    [InlineData("--limit", "501")]
    [InlineData("--limit", "abc")]
    [InlineData("--limit", null)]
    [InlineData("--user", "   ")]
    [InlineData("--user", null)]
    [InlineData("--unknown", null)]
    [InlineData("extra", null)]
    public async Task SessionsCommand_InvalidArguments_ExitOne(string arg1, string? arg2)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryAuthSessionStore store = new(clock);

        string[] args = arg2 is null ? ["auth:sessions", arg1] : ["auth:sessions", arg1, arg2];

        using TestConsole console = CreateConsole();
        int exitCode = await KernApp.RunAsync(args, CreateCommandOptions(clock, console, store), ct);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task RevokeCommand_RevokesByIdAndByUser()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryAuthSessionStore store = new(clock);

        Guid singleId = Guid.CreateVersion7();
        Guid userSession1 = Guid.CreateVersion7();
        Guid userSession2 = Guid.CreateVersion7();
        Guid otherUserSession = Guid.CreateVersion7();

        await store.CreateAsync(singleId, "hash-cmd-single", "alice", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(userSession1, "hash-cmd-u1", "bob", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(userSession2, "hash-cmd-u2", "bob", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(otherUserSession, "hash-cmd-other", "carol", _defaultTicket, _fixedNow.AddHours(2), ct);

        using (TestConsole firstRevoke = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["auth:revoke", singleId.ToString("D", CultureInfo.InvariantCulture)],
                CreateCommandOptions(clock, firstRevoke, store),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains("Revoked session", firstRevoke.Output, StringComparison.Ordinal);
        }

        using (TestConsole repeatRevoke = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["auth:revoke", singleId.ToString("D", CultureInfo.InvariantCulture)],
                CreateCommandOptions(clock, repeatRevoke, store),
                ct);

            Assert.Equal(1, exitCode);
        }

        using (TestConsole revokeUser = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _revokeBobArgs,
                CreateCommandOptions(clock, revokeUser, store),
                ct);

            Assert.Equal(0, exitCode);
            Assert.Contains("Revoked 2 active sessions for user 'bob'.", revokeUser.Output, StringComparison.Ordinal);
        }

        Assert.Empty(await store.ListActiveAsync(userId: "bob", limit: 10, ct));
        AuthSessionSummary remaining = Assert.Single(await store.ListActiveAsync(limit: 10, cancellationToken: ct));
        Assert.Equal(otherUserSession, remaining.SessionId);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("not-a-guid", null, null)]
    [InlineData("00000000-0000-0000-0000-000000000000", null, null)]
    [InlineData("--user", null, null)]
    [InlineData("--user", "   ", null)]
    [InlineData("--unknown", null, null)]
    [InlineData("11111111-1111-7111-8111-111111111111", "--user", "alice")]
    public async Task RevokeCommand_InvalidArguments_ExitOne(string? arg1, string? arg2, string? arg3)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryAuthSessionStore store = new(clock);

        List<string> args = ["auth:revoke"];
        if (arg1 is not null)
        {
            args.Add(arg1);
        }

        if (arg2 is not null)
        {
            args.Add(arg2);
        }

        if (arg3 is not null)
        {
            args.Add(arg3);
        }

        using TestConsole console = CreateConsole();
        int exitCode = await KernApp.RunAsync([.. args], CreateCommandOptions(clock, console, store), ct);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task PruneCommand_RemovesExpiredAndRevokedAndRejectsUnexpectedArguments()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryAuthSessionStore store = new(clock);

        using (TestConsole emptyConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(_pruneArgs, CreateCommandOptions(clock, emptyConsole, store), ct);
            Assert.Equal(0, exitCode);
            Assert.Contains("No expired or revoked auth sessions to prune.", emptyConsole.Output, StringComparison.Ordinal);
        }

        Guid activeId = Guid.CreateVersion7();
        Guid revokedId = Guid.CreateVersion7();
        Guid expiredId = Guid.CreateVersion7();

        await store.CreateAsync(activeId, "hash-p-active", "alice", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(revokedId, "hash-p-revoked", "alice", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(expiredId, "hash-p-expired", "bob", _defaultTicket, _fixedNow.AddMinutes(5), ct);
        Assert.True(await store.RevokeByIdAsync(revokedId, ct));
        clock.Advance(TimeSpan.FromMinutes(10));

        using (TestConsole pruneConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(_pruneArgs, CreateCommandOptions(clock, pruneConsole, store), ct);
            Assert.Equal(0, exitCode);
            Assert.Contains("Pruned 2 expired or revoked auth sessions.", pruneConsole.Output, StringComparison.Ordinal);
        }

        AuthSessionSummary remaining = Assert.Single(await store.ListActiveAsync(limit: 10, cancellationToken: ct));
        Assert.Equal(activeId, remaining.SessionId);

        using (TestConsole badArgsConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(_pruneExtraArgs, CreateCommandOptions(clock, badArgsConsole, store), ct);
            Assert.Equal(1, exitCode);
        }
    }

    [Fact]
    public async Task KernAuthPackage_WiresServicesMiddlewareAndCommands()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using TestConsole console = CreateConsole();
        KernOptions options = new()
        {
            AppName = "Kern Auth Package Test",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
        };
        options.Packages.Add(new KernAuthPackage(static auth =>
        {
            auth.ApplicationName = "PackageTestApp";
            auth.CookieName = "__pkg_session";
        }));

        IReadOnlyList<IKernCommand> commands = KernApp.GetAllCommands(options);
        Assert.Contains(commands, static c => string.Equals(c.Name, "auth:sessions", StringComparison.Ordinal));
        Assert.Contains(commands, static c => string.Equals(c.Name, "auth:revoke", StringComparison.Ordinal));
        Assert.Contains(commands, static c => string.Equals(c.Name, "auth:prune", StringComparison.Ordinal));

        int exitCode = await KernApp.RunAsync(_pruneArgs, options, ct);
        Assert.Equal(0, exitCode);
        Assert.Contains("No expired or revoked auth sessions to prune.", console.Output, StringComparison.Ordinal);
    }

    private static KernOptions CreateCommandOptions(
        TimeProvider timeProvider,
        TestConsole console,
        IAuthSessionStore store)
    {
        KernOptions options = new()
        {
            AppName = "Kern Auth Validation Tests",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddSingleton(timeProvider);
                services.AddKernAuth(static _ => { });
                services.AddSingleton(store);
            },
        };

        options.AddKernAuthCommands();
        return options;
    }

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(200);
        return console;
    }

    private static async Task<RepositoryHarness> CreateRepositoryAsync(string repoKind, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(repoKind, _inMemoryRepo, StringComparison.Ordinal))
        {
            return new RepositoryHarness(new InMemoryDataProtectionKeyRepository(), timeProvider, null, null);
        }

        if (string.Equals(repoKind, _postgresRepo, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                GetAdminConnectionString(),
                cancellationToken: ct);
            PostgresDataProtectionKeyRepository postgres = new(database.ConnectionString, timeProvider);
            return new RepositoryHarness(postgres, timeProvider, postgres, database);
        }

        throw new ArgumentOutOfRangeException(nameof(repoKind), repoKind, "Unknown XML repository kind.");
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class RepositoryHarness(
        IXmlRepository repository,
        FakeTimeProvider timeProvider,
        IDisposable? repositoryDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public IXmlRepository Repository { get; } = repository;

        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public async ValueTask DisposeAsync()
        {
            repositoryDisposable?.Dispose();

            if (databaseDisposable is not null)
            {
                await databaseDisposable.DisposeAsync();
            }
        }
    }
}
