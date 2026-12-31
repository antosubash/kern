using Microsoft.Extensions.DependencyInjection;

namespace Kern.Testing;

/// <summary>
/// Per-instance configuration for <see cref="KernTestApp{TEntryPoint}"/>.
/// </summary>
public sealed class KernTestAppOptions
{
    private readonly Dictionary<string, string?> _settings = new(StringComparer.Ordinal);
    private bool _useFakeMail = true;
    private bool _useFakeQueue = true;
    private bool _useFakeStorage = true;
    private bool _useFakeRealtime = true;
    private bool _useFakeAuthSessions = true;

    /// <summary>
    /// Gets or sets the master toggle controlling whether subsystem fakes are swapped in by default.
    /// Individual toggles (<see cref="UseFakeMail"/>, <see cref="UseFakeQueue"/>, etc.) can override this setting.
    /// </summary>
    public bool UseFakes
    {
        get => _useFakeMail || _useFakeQueue || _useFakeStorage || _useFakeRealtime || _useFakeAuthSessions;
        set
        {
            _useFakeMail = value;
            _useFakeQueue = value;
            _useFakeStorage = value;
            _useFakeRealtime = value;
            _useFakeAuthSessions = value;
        }
    }

    public bool UseFakeMail
    {
        get => _useFakeMail;
        set => _useFakeMail = value;
    }

    public bool UseFakeQueue
    {
        get => _useFakeQueue;
        set => _useFakeQueue = value;
    }

    public bool UseFakeStorage
    {
        get => _useFakeStorage;
        set => _useFakeStorage = value;
    }

    public bool UseFakeRealtime
    {
        get => _useFakeRealtime;
        set => _useFakeRealtime = value;
    }

    public bool UseFakeAuthSessions
    {
        get => _useFakeAuthSessions;
        set => _useFakeAuthSessions = value;
    }

    /// <summary>
    /// Gets or sets whether real domain event listeners are suppressed by default (events are still recorded).
    /// Defaults to <c>false</c> so integration tests execute real listeners unless opted in here or via <c>app.Events.Fake()</c>.
    /// </summary>
    public bool UseFakeEvents { get; set; }

    /// <summary>
    /// Gets or sets the starting UTC timestamp for the per-instance <c>FakeTimeProvider</c>.
    /// </summary>
    public DateTimeOffset? StartTimeUtc { get; set; }

    /// <summary>
    /// Gets or sets the host environment name (for example, <c>"Testing"</c> or <c>"Development"</c>).
    /// </summary>
    public string? EnvironmentName { get; set; }

    /// <summary>
    /// Gets or sets an optional service configuration callback run after fake swaps.
    /// </summary>
    public Action<IServiceCollection>? ConfigureServices { get; set; }

    internal string? PostgresAdminConnectionString { get; private set; }

    internal Func<string, CancellationToken, Task>? PostgresMigrateAsync { get; private set; }

    internal Action<IServiceCollection, string>? PostgresConfigureServices { get; private set; }

    internal IReadOnlyDictionary<string, string?> Settings => _settings;

    /// <summary>
    /// Provisions an isolated <c>KernPostgresTestDatabase</c> for this <see cref="KernTestApp{TEntryPoint}"/> instance
    /// and drops it automatically on disposal.
    /// </summary>
    public KernTestAppOptions UsePostgres(
        string adminConnectionString,
        Func<string, CancellationToken, Task>? migrateAsync = null,
        Action<IServiceCollection, string>? configureServices = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);

        PostgresAdminConnectionString = adminConnectionString;
        PostgresMigrateAsync = migrateAsync;
        PostgresConfigureServices = configureServices;
        return this;
    }

    /// <summary>
    /// Sets the host environment name for this test application instance.
    /// </summary>
    public KernTestAppOptions ConfigureEnvironment(string environmentName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);

        EnvironmentName = environmentName;
        return this;
    }

    /// <summary>
    /// Adds or overrides in-memory configuration settings for this test application instance.
    /// </summary>
    public KernTestAppOptions ConfigureSettings(IEnumerable<KeyValuePair<string, string?>> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        foreach ((string key, string? value) in settings)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            _settings[key] = value;
        }

        return this;
    }
}
