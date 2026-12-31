using System.Globalization;
using System.Xml.Linq;
using Kern.Data;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Npgsql;
using NpgsqlTypes;

namespace Kern.Auth.Stores;

public sealed class PostgresDataProtectionKeyRepository : IXmlRepository, IDisposable
{
    private const string _selectKeysSql = """
        SELECT xml
        FROM kern_data_protection_keys
        ORDER BY created_at ASC, friendly_name ASC;
        """;

    private const string _upsertKeySql = """
        INSERT INTO kern_data_protection_keys (friendly_name, xml, created_at)
        VALUES (@name, @xml, @now)
        ON CONFLICT (friendly_name) DO UPDATE SET xml = EXCLUDED.xml;
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;
    private readonly bool _ownsDataSource;
    private int _disposed;
    private volatile bool _schemaEnsured;

    public PostgresDataProtectionKeyRepository(string connectionString, TimeProvider? timeProvider = null)
    {
        KernPostgresValidator.Validate(new KernPostgresOptions { ConnectionString = connectionString });

        _dataSource = NpgsqlDataSource.Create(KernDataExtensions.ApplyDefaultPerformanceSettings(connectionString));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsDataSource = true;
    }

    internal PostgresDataProtectionKeyRepository(
        NpgsqlDataSource dataSource,
        TimeProvider? timeProvider = null,
        bool ownsDataSource = false)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        _dataSource = dataSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsDataSource = ownsDataSource;
    }

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        ThrowIfDisposed();
        EnsureInitialized();

        using NpgsqlConnection connection = _dataSource.OpenConnection();
        using NpgsqlCommand command = new(_selectKeysSql, connection);
        using NpgsqlDataReader reader = command.ExecuteReader();

        List<XElement> elements = [];
        while (reader.Read())
        {
            elements.Add(XElement.Parse(reader.GetString(0)));
        }

        return elements;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(element);
        EnsureInitialized();

        string keyName = string.IsNullOrWhiteSpace(friendlyName)
            ? Guid.CreateVersion7().ToString("D", CultureInfo.InvariantCulture)
            : friendlyName;
        string xml = element.ToString(SaveOptions.DisableFormatting);
        DateTimeOffset createdAt = _timeProvider.GetUtcNow().ToUniversalTime();

        using NpgsqlConnection connection = _dataSource.OpenConnection();
        using NpgsqlCommand command = new(_upsertKeySql, connection);
        command.Parameters.Add("name", NpgsqlDbType.Text).Value = keyName;
        command.Parameters.Add("xml", NpgsqlDbType.Text).Value = xml;
        command.Parameters.Add("now", NpgsqlDbType.TimestampTz).Value = createdAt;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsDataSource)
        {
            _dataSource.Dispose();
        }
    }

    private void EnsureInitialized()
    {
        if (_schemaEnsured)
        {
            return;
        }

        PostgresAuthSchema.Ensure(_dataSource);
        _schemaEnsured = true;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
