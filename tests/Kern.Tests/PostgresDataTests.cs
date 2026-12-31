using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Data;
using Kern.Data.Testing;
using Kern.Playground.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed partial class PostgresDataTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _secretSentinel = "SuperSecretPass123!";

    private static readonly string[] _dbStatusArgs = ["db:status"];
    private static readonly string[] _dbMigrateArgs = ["db:migrate"];

    [Fact]
    public void Validator_AcceptsValidOptions()
    {
        KernPostgresOptions options = new()
        {
            ConnectionString = _defaultPostgresConnectionString,
            MaxRetryCount = 3,
            CommandTimeoutSeconds = 30,
        };

        Exception? exception = Record.Exception(() => KernPostgresValidator.Validate(options));

        Assert.Null(exception);
    }

    [Fact]
    public void Validator_AcceptsZeroRetriesAndNullTimeout()
    {
        KernPostgresOptions options = new()
        {
            ConnectionString = _defaultPostgresConnectionString,
            MaxRetryCount = 0,
            CommandTimeoutSeconds = null,
        };

        Exception? exception = Record.Exception(() => KernPostgresValidator.Validate(options));

        Assert.Null(exception);
    }

    [Fact]
    public void Validator_CollectsAllErrorsInSingleException()
    {
        KernPostgresOptions options = new()
        {
            ConnectionString = "   ",
            MaxRetryCount = -1,
            CommandTimeoutSeconds = 0,
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => KernPostgresValidator.Validate(options));

        Assert.Contains("3 errors", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionString", exception.Message, StringComparison.Ordinal);
        Assert.Contains("MaxRetryCount", exception.Message, StringComparison.Ordinal);
        Assert.Contains("CommandTimeoutSeconds", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_NegativeCommandTimeout_IsRejected()
    {
        KernPostgresOptions options = new()
        {
            ConnectionString = _defaultPostgresConnectionString,
            CommandTimeoutSeconds = -5,
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => KernPostgresValidator.Validate(options));

        Assert.Contains("CommandTimeoutSeconds", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_InvalidConnectionStringSyntax_DoesNotLeakSecret()
    {
        string invalidConnectionString = $"Host=127.0.0.1;Password={_secretSentinel};InvalidSyntaxNoEquals";
        KernPostgresOptions options = new()
        {
            ConnectionString = invalidConnectionString,
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => KernPostgresValidator.Validate(options));

        Assert.Contains("ConnectionString is not a valid Npgsql connection string.", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretSentinel, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(invalidConnectionString, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Database=kern;Username=kern;Password=" + _secretSentinel, "Host")]
    [InlineData("Host=127.0.0.1;Port=5432;Username=kern;Password=" + _secretSentinel, "Database")]
    public void Validator_MissingHostOrDatabase_DoesNotLeakSecret(string connectionString, string expectedMissingField)
    {
        KernPostgresOptions options = new()
        {
            ConnectionString = connectionString,
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => KernPostgresValidator.Validate(options));

        Assert.Contains(expectedMissingField, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretSentinel, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestDatabase_CreatesIsolatedDatabaseAndDropsOnDispose()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string adminConnectionString = GetAdminConnectionString();

        string databaseName;
        await using (KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            adminConnectionString,
            cancellationToken: cancellationToken))
        {
            databaseName = database.DatabaseName;
            Assert.Matches(SafeDatabaseNameRegex(), databaseName);

            NpgsqlConnectionStringBuilder builder = new(database.ConnectionString);
            Assert.Equal(databaseName, builder.Database);
            Assert.True(await DatabaseExistsAsync(adminConnectionString, databaseName, cancellationToken));
        }

        Assert.False(await DatabaseExistsAsync(adminConnectionString, databaseName, cancellationToken));
    }

    [Fact]
    public async Task TestDatabase_DropsDatabaseWhenMigrateCallbackThrows()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string adminConnectionString = GetAdminConnectionString();
        string? capturedDatabaseName = null;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => KernPostgresTestDatabase.CreateAsync(
                adminConnectionString,
                (connectionString, _) =>
                {
                    capturedDatabaseName = new NpgsqlConnectionStringBuilder(connectionString).Database;
                    throw new InvalidOperationException("Simulated migration failure.");
                },
                cancellationToken));

        Assert.Equal("Simulated migration failure.", exception.Message);
        Assert.NotNull(capturedDatabaseName);
        Assert.Matches(SafeDatabaseNameRegex(), capturedDatabaseName);
        Assert.False(await DatabaseExistsAsync(adminConnectionString, capturedDatabaseName, cancellationToken));
    }

    [Fact]
    public async Task DatabaseCommands_StatusAndMigrateLifecycle()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        using (TestConsole beforeConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _dbStatusArgs,
                CreateDatabaseCommandOptions(database.ConnectionString, beforeConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("InitialTasks", beforeConsole.Output, StringComparison.Ordinal);
            Assert.Contains("Pending", beforeConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole migrateConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _dbMigrateArgs,
                CreateDatabaseCommandOptions(database.ConnectionString, migrateConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("InitialTasks", migrateConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole secondMigrateConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _dbMigrateArgs,
                CreateDatabaseCommandOptions(database.ConnectionString, secondMigrateConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("Database is up to date.", secondMigrateConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole afterConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                _dbStatusArgs,
                CreateDatabaseCommandOptions(database.ConnectionString, afterConsole),
                cancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains("InitialTasks", afterConsole.Output, StringComparison.Ordinal);
            Assert.Contains("Applied", afterConsole.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("Pending", afterConsole.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DatabaseCommands_StatusRunsSingleHistoryCheckAndSuppressesInfoLogs()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        HistoryQueryCountingInterceptor interceptor = new();
        bool? infoEnabled = null;
        bool? warningEnabled = null;

        using TestConsole console = CreateConsole();
        KernOptions options = new()
        {
            AppName = "Kern Data Tests",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddDbContext<PlaygroundDbContext>(dbOptions =>
                {
                    dbOptions.UseNpgsql(database.ConnectionString);
                    dbOptions.AddInterceptors(interceptor);
                });
            },
        };

        options.AddKernDatabaseCommands<PlaygroundDbContext>();
        options.Commands.Add(new LogLevelProbeCommand((info, warning) =>
        {
            infoEnabled = info;
            warningEnabled = warning;
        }));

        int statusExitCode = await KernApp.RunAsync(_dbStatusArgs, options, cancellationToken);
        int probeExitCode = await KernApp.RunAsync(["test:log-probe"], options, cancellationToken);

        Assert.Equal(0, statusExitCode);
        Assert.Equal(0, probeExitCode);
        Assert.Equal(1, interceptor.HistoryTableChecks);
        Assert.False(infoEnabled);
        Assert.True(warningEnabled);
    }

    [Fact]
    public async Task DatabaseCommands_UnknownArguments_ExitOne()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        using (TestConsole statusConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["db:status", "--unknown"],
                CreateDatabaseCommandOptions(database.ConnectionString, statusConsole),
                cancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Contains("--unknown", statusConsole.Output, StringComparison.Ordinal);
        }

        using (TestConsole migrateConsole = CreateConsole())
        {
            int exitCode = await KernApp.RunAsync(
                ["db:migrate", "--unknown"],
                CreateDatabaseCommandOptions(database.ConnectionString, migrateConsole),
                cancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Contains("--unknown", migrateConsole.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HealthEndpoint_WithHealthyPostgres_ReturnsOk()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        KernOptions options = CreateHealthTestOptions(database.ConnectionString);

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage response = await client.GetAsync(new Uri("/up", UriKind.Relative), cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", body);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task HealthEndpoint_WithUnreachablePostgres_ReturnsServiceUnavailableWithoutLeakingSecret()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string unreachableConnectionString =
            $"Host=127.0.0.1;Port=1;Database=kern;Username=kern;Password={_secretSentinel};Timeout=1;Command Timeout=1";

        KernOptions options = CreateHealthTestOptions(unreachableConnectionString);

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage liveResponse = await client.GetAsync(new Uri("/up", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, liveResponse.StatusCode);

        using HttpResponseMessage response = await client.GetAsync(new Uri("/ready", UriKind.Relative), cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain(_secretSentinel, body, StringComparison.Ordinal);
        Assert.DoesNotContain(unreachableConnectionString, body, StringComparison.Ordinal);

        await app.StopAsync(cancellationToken);
    }

    private static KernOptions CreateDatabaseCommandOptions(string connectionString, TestConsole console)
    {
        KernOptions options = new()
        {
            AppName = "Kern Data Tests",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddKernPostgres<PlaygroundDbContext>(postgres =>
                {
                    postgres.ConnectionString = connectionString;
                    postgres.MaxRetryCount = 0;
                });
            },
        };

        options.AddKernDatabaseCommands<PlaygroundDbContext>();
        return options;
    }

    private static KernOptions CreateHealthTestOptions(string connectionString) =>
        new()
        {
            AppName = "Kern Data Health Tests",
            HealthPath = "/up",
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services =>
            {
                services.AddKernPostgres<PlaygroundDbContext>(postgres =>
                {
                    postgres.ConnectionString = connectionString;
                    postgres.MaxRetryCount = 0;
                });
            },
        };

    private static async Task<bool> DatabaseExistsAsync(
        string adminConnectionString,
        string databaseName,
        CancellationToken cancellationToken)
    {
        NpgsqlConnectionStringBuilder builder = new(adminConnectionString)
        {
            Pooling = false,
        };

        await using NpgsqlConnection connection = new(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using NpgsqlCommand command = new(
            "SELECT COUNT(*) FROM pg_database WHERE datname = @dbName;",
            connection);
        command.Parameters.AddWithValue("dbName", databaseName);

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture) > 0;
    }

    private static TestConsole CreateConsole()
    {
        TestConsole console = new();
        console.Width(120);
        return console;
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    [GeneratedRegex("^kern_test_[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeDatabaseNameRegex();

    private sealed class HistoryQueryCountingInterceptor : DbCommandInterceptor
    {
        private int _historyTableChecks;

        public int HistoryTableChecks => Volatile.Read(ref _historyTableChecks);

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("__EFMigrationsHistory", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _historyTableChecks);
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("__EFMigrationsHistory", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _historyTableChecks);
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class LogLevelProbeCommand(Action<bool, bool> report) : IKernCommand
    {
        public string Name => "test:log-probe";

        public string Description => "Probe effective EF Core SQL log levels in CLI mode";

        public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
        {
            ILogger logger = context.App.Services
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");

            report(logger.IsEnabled(LogLevel.Information), logger.IsEnabled(LogLevel.Warning));
            return Task.FromResult(0);
        }
    }

    [Fact]
    public void ApplyDefaultPerformanceSettings_SetsAutoPrepareAndNoResetByDefaultAndRespectsExplicitOverrides()
    {
        string defaulted = KernDataExtensions.ApplyDefaultPerformanceSettings("Host=127.0.0.1;Database=kern_app");
        NpgsqlConnectionStringBuilder defaultedBuilder = new(defaulted);
        Assert.Equal(64, defaultedBuilder.MaxAutoPrepare);
        Assert.Equal(2, defaultedBuilder.AutoPrepareMinUsages);
        Assert.True(defaultedBuilder.NoResetOnClose);

        string overridden = KernDataExtensions.ApplyDefaultPerformanceSettings(
            "Host=127.0.0.1;Database=kern_app;Max Auto Prepare=0;No Reset On Close=false");
        NpgsqlConnectionStringBuilder overriddenBuilder = new(overridden);
        Assert.Equal(0, overriddenBuilder.MaxAutoPrepare);
        Assert.False(overriddenBuilder.NoResetOnClose);
    }
}
