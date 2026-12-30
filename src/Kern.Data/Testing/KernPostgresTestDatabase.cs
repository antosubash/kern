using System.Text.RegularExpressions;
using Npgsql;

namespace Kern.Data.Testing;

public sealed partial class KernPostgresTestDatabase : IAsyncDisposable
{
    private readonly string _adminConnectionString;
    private int _disposed;

    private KernPostgresTestDatabase(
        string adminConnectionString,
        string databaseName,
        string connectionString)
    {
        _adminConnectionString = adminConnectionString;
        DatabaseName = databaseName;
        ConnectionString = connectionString;
    }

    public string DatabaseName { get; }

    public string ConnectionString { get; }

    public static async Task<KernPostgresTestDatabase> CreateAsync(
        string adminConnectionString,
        Func<string, CancellationToken, Task>? migrateAsync = null,
        CancellationToken cancellationToken = default)
    {
        KernPostgresValidator.Validate(new KernPostgresOptions
        {
            ConnectionString = adminConnectionString
        });

        string databaseName = $"kern_test_{Guid.NewGuid():N}";
        EnsureSafeDatabaseName(databaseName);

        NpgsqlConnectionStringBuilder adminBuilder = new(adminConnectionString)
        {
            Pooling = false
        };
        string safeAdminConnectionString = adminBuilder.ConnectionString;

        NpgsqlConnectionStringBuilder testBuilder = new(adminConnectionString)
        {
            Database = databaseName,
            Pooling = false
        };
        string testConnectionString = testBuilder.ConnectionString;

        await using (NpgsqlConnection adminConnection = new(safeAdminConnectionString))
        {
            await adminConnection.OpenAsync(cancellationToken);

            // DDL identifiers cannot be parameterized; databaseName is strictly verified by SafeDatabaseNameRegex.
#pragma warning disable CA2100
            await using NpgsqlCommand createCommand = new($"CREATE DATABASE \"{databaseName}\";", adminConnection);
#pragma warning restore CA2100
            await createCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        KernPostgresTestDatabase database = new(
            safeAdminConnectionString,
            databaseName,
            testConnectionString);

        if (migrateAsync is not null)
        {
            try
            {
                await migrateAsync(testConnectionString, cancellationToken);
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        return database;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        EnsureSafeDatabaseName(DatabaseName);

        await using NpgsqlConnection adminConnection = new(_adminConnectionString);
        await adminConnection.OpenAsync();

        await using (NpgsqlCommand terminateCommand = new(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @dbName AND pid <> pg_backend_pid();",
            adminConnection))
        {
            terminateCommand.Parameters.AddWithValue("dbName", DatabaseName);
            await terminateCommand.ExecuteNonQueryAsync();
        }

        // DDL identifiers cannot be parameterized; DatabaseName is strictly verified by SafeDatabaseNameRegex.
#pragma warning disable CA2100
        await using NpgsqlCommand dropCommand = new(
            $"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE);",
            adminConnection);
#pragma warning restore CA2100
        await dropCommand.ExecuteNonQueryAsync();
    }

    private static void EnsureSafeDatabaseName(string databaseName)
    {
        if (!SafeDatabaseNameRegex().IsMatch(databaseName))
        {
            throw new ArgumentException("Generated database name failed safety validation.", nameof(databaseName));
        }
    }

    [GeneratedRegex("^kern_test_[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeDatabaseNameRegex();
}
