using System.Security.Claims;
using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Kern.Mail;
using Kern.Mail.Rendering;
using Kern.Mail.Transports;
using Kern.Realtime;
using Kern.Realtime.Drivers;
using Kern.Storage;
using Kern.Storage.Drivers;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Testing;

/// <summary>
/// Isolated, per-test application host wrapping <see cref="WebApplicationFactory{TEntryPoint}"/> with a deterministic
/// <see cref="FakeTimeProvider"/>, optional isolated PostgreSQL database, provider-agnostic authentication helpers,
/// and scoped assertion facades for Kern subsystems.
/// </summary>
public sealed class KernTestApp<TEntryPoint> : IAsyncDisposable
    where TEntryPoint : class
{
    private readonly KernTestAppOptions _options;
    private readonly FakeMailState _mailState = new();
    private readonly FakeJobState _jobState = new();
    private readonly FakeRealtimeState _realtimeState = new();
    private readonly FakeEventState _eventState = new();
    private readonly TestWebApplicationFactory _factory;

    private KernPostgresTestDatabase? _postgresDatabase;
    private bool _hasMailFake;
    private bool _hasQueueFake;
    private bool _hasStorageFake;
    private bool _hasRealtimeFake;
    private bool _hasEventsFake;
    private bool _initialized;
    private int _disposed;

    public KernTestApp(Action<KernTestAppOptions>? configure = null)
    {
        _options = new KernTestAppOptions();
        configure?.Invoke(_options);

        Time = _options.StartTimeUtc is { } startTime
            ? new FakeTimeProvider(startTime)
            : new FakeTimeProvider();

        Mail = new KernMailAssertions(_mailState);
        Jobs = new KernJobAssertions(_jobState, () => Services);
        Storage = new KernStorageAssertions(() => Services);
        Realtime = new KernRealtimeAssertions(_realtimeState);
        Events = new KernEventAssertions(_eventState);

        if (_options.UseFakeEvents)
        {
            _eventState.SetSuppression(FakeEventSuppressionMode.All, []);
        }

        _factory = new TestWebApplicationFactory(this);
    }

    public FakeTimeProvider Time { get; }

    public KernPostgresTestDatabase? PostgresDatabase => _postgresDatabase;

    public string? PostgresConnectionString => _postgresDatabase?.ConnectionString;

    public IServiceProvider Services
    {
        get
        {
            EnsureReadyForHostAccess();
            return _factory.Services;
        }
    }

    public KernMailAssertions Mail
    {
        get
        {
            EnsureMailAvailable();
            return field;
        }
    }

    public KernJobAssertions Jobs
    {
        get
        {
            EnsureQueueAvailable();
            return field;
        }
    }

    public KernStorageAssertions Storage
    {
        get
        {
            EnsureStorageAvailable();
            return field;
        }
    }

    public KernRealtimeAssertions Realtime
    {
        get
        {
            EnsureRealtimeAvailable();
            return field;
        }
    }

    public KernEventAssertions Events
    {
        get
        {
            EnsureEventsAvailable();
            return field;
        }
    }

#pragma warning disable CA1000 // Async factory method allows awaiting isolated PostgreSQL provisioning without sync-over-async.
    public static async Task<KernTestApp<TEntryPoint>> CreateAsync(
        Action<KernTestAppOptions>? configure = null,
        CancellationToken cancellationToken = default)
#pragma warning restore CA1000
    {
        KernTestApp<TEntryPoint> app = new(configure);
        try
        {
            await app.InitializeAsync(cancellationToken);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_initialized)
        {
            return;
        }

        if (_options.PostgresAdminConnectionString is not null)
        {
            _postgresDatabase = await KernPostgresTestDatabase.CreateAsync(
                _options.PostgresAdminConnectionString,
                _options.PostgresMigrateAsync,
                cancellationToken);
        }

        _initialized = true;
    }

    public HttpClient CreateClient(WebApplicationFactoryClientOptions? options = null)
    {
        EnsureReadyForHostAccess();
        WebApplicationFactoryClientOptions clientOptions = options ?? new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        };

        return _factory.CreateClient(clientOptions);
    }

    public async Task<HttpClient> ActingAsAsync(
        string userId,
        string? displayName = null,
        IReadOnlyList<string>? roles = null,
        IReadOnlyList<Claim>? claims = null,
        string? authenticationScheme = null,
        CancellationToken cancellationToken = default)
    {
        EnsureReadyForHostAccess();

        string cookieHeader = await SessionMinter.MintCookieHeaderAsync(
            Services,
            userId,
            displayName,
            roles,
            claims,
            authenticationScheme,
            cancellationToken);

        HttpClient client = CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", cookieHeader);
        return client;
    }

    /// <summary>
    /// Runs registered <c>IKernSeeder</c> implementations in this test app's isolated host.
    /// </summary>
    public Task<Kern.Data.Seeding.KernSeederResult> SeedAsync(
        string? seederName = null,
        CancellationToken cancellationToken = default)
    {
        Kern.Data.Seeding.IKernSeederRunner runner =
            Services.GetRequiredService<Kern.Data.Seeding.IKernSeederRunner>();
        return runner.RunAsync(seederName, allowProduction: false, dryRun: false, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _factory.DisposeAsync();
        }
        finally
        {
            if (_postgresDatabase is not null)
            {
                await _postgresDatabase.DisposeAsync();
                _postgresDatabase = null;
            }
        }
    }

    private void EnsureReadyForHostAccess()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_initialized)
        {
            if (_options.PostgresAdminConnectionString is not null)
            {
                throw new InvalidOperationException(
                    "Use KernTestApp<TEntryPoint>.CreateAsync(...) or await InitializeAsync() before accessing Services or CreateClient() when UsePostgres is configured.");
            }

            _initialized = true;
        }
    }

    private void EnsureMailAvailable()
    {
        _ = Services;
        if (!_hasMailFake)
        {
            throw new InvalidOperationException(
                _options.UseFakeMail
                    ? "Kern.Mail is not registered in this application."
                    : "Mail assertions require UseFakeMail to be enabled.");
        }
    }

    private void EnsureQueueAvailable()
    {
        _ = Services;
        if (!_hasQueueFake)
        {
            throw new InvalidOperationException(
                _options.UseFakeQueue
                    ? "Kern.Jobs is not registered in this application."
                    : "Job assertions require UseFakeQueue to be enabled.");
        }
    }

    private void EnsureStorageAvailable()
    {
        _ = Services;
        if (!_hasStorageFake)
        {
            throw new InvalidOperationException(
                _options.UseFakeStorage
                    ? "Kern.Storage is not registered in this application."
                    : "Storage assertions require UseFakeStorage to be enabled.");
        }
    }

    private void EnsureRealtimeAvailable()
    {
        _ = Services;
        if (!_hasRealtimeFake)
        {
            throw new InvalidOperationException(
                _options.UseFakeRealtime
                    ? "Kern.Realtime is not registered in this application."
                    : "Realtime assertions require UseFakeRealtime to be enabled.");
        }
    }

    private void EnsureEventsAvailable()
    {
        _ = Services;
        if (!_hasEventsFake)
        {
            throw new InvalidOperationException("KernEventsPackage is not registered in this application.");
        }
    }

    private void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (_options.EnvironmentName is not null)
        {
            builder.UseEnvironment(_options.EnvironmentName);
        }

        if (_options.Settings.Count > 0 || _postgresDatabase is not null)
        {
            Dictionary<string, string?> settings = new(_options.Settings, StringComparer.Ordinal);
            if (_postgresDatabase is not null)
            {
                settings.TryAdd("DATABASE_URL", _postgresDatabase.ConnectionString);
                settings.TryAdd("ConnectionStrings:Default", _postgresDatabase.ConnectionString);
            }

            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        }

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);

            if (_postgresDatabase is not null && _options.PostgresConfigureServices is not null)
            {
                _options.PostgresConfigureServices(services, _postgresDatabase.ConnectionString);
            }

            SwapMailFakes(services);
            SwapQueueFakes(services);
            SwapStorageFakes(services);
            SwapRealtimeFakes(services);
            SwapAuthSessionFakes(services);
            SwapEventInterceptor(services);

            _options.ConfigureServices?.Invoke(services);
        });
    }

    private void SwapEventInterceptor(IServiceCollection services)
    {
        if (!HasService<Kern.Core.Events.IKernEventDispatcher>(services))
        {
            return;
        }

        _hasEventsFake = true;
        services.RemoveAll<Kern.Core.Events.IKernEventDispatchInterceptor>();
        services.AddSingleton<Kern.Core.Events.IKernEventDispatchInterceptor>(_eventState);
    }

    private void SwapMailFakes(IServiceCollection services)
    {
        if (!_options.UseFakeMail || !HasService<IMailTransport>(services))
        {
            return;
        }

        _hasMailFake = true;

        ServiceDescriptor? existingRenderer = services.LastOrDefault(static descriptor => descriptor.ServiceType == typeof(IKernMailTemplateRenderer));
        services.AddScoped<ScopedMailCapture>();

        if (existingRenderer is not null)
        {
            services.RemoveAll<IKernMailTemplateRenderer>();
            services.AddScoped<IKernMailTemplateRenderer>(sp =>
            {
                IKernMailTemplateRenderer inner = CreateFromDescriptor<IKernMailTemplateRenderer>(sp, existingRenderer);
                ScopedMailCapture capture = sp.GetRequiredService<ScopedMailCapture>();
                return new RecordingMailTemplateRenderer(inner, _mailState, capture);
            });
        }

        services.RemoveAll<InMemoryMailTransport>();
        services.RemoveAll<IMailTransport>();
        services.AddSingleton(sp =>
        {
            KernMailOptions options = sp.GetService<KernMailOptions>() ?? new KernMailOptions();
            InMemoryMailTransport transport = new(options, Time);
            _mailState.AttachTransport(transport);
            return transport;
        });
        services.AddSingleton<IMailTransport>(sp =>
            new RecordingMailTransport(
                sp.GetRequiredService<InMemoryMailTransport>(),
                _mailState,
                Time));

        if (HasService<IKernMailer>(services))
        {
            services.RemoveAll<IKernMailer>();
            services.AddScoped<IKernMailer>(sp =>
            {
                KernMailer inner = ActivatorUtilities.CreateInstance<KernMailer>(sp);
                KernMailOptions options = sp.GetService<KernMailOptions>() ?? new KernMailOptions();
                ScopedMailCapture capture = sp.GetRequiredService<ScopedMailCapture>();
                return new RecordingKernMailer(inner, options, _mailState, capture, Time);
            });
        }
    }

    private void SwapQueueFakes(IServiceCollection services)
    {
        if (!_options.UseFakeQueue || !HasService<IQueueDriver>(services))
        {
            return;
        }

        _hasQueueFake = true;

        services.RemoveAll<InMemoryQueueDriver>();
        services.RemoveAll<IQueueDriver>();
        services.AddSingleton(_ => new InMemoryQueueDriver(Time));
        services.AddSingleton<IQueueDriver>(sp =>
            new RecordingQueueDriver(sp.GetRequiredService<InMemoryQueueDriver>(), _jobState));
    }

    private void SwapStorageFakes(IServiceCollection services)
    {
        if (!_options.UseFakeStorage || !HasService<IKernStorage>(services))
        {
            return;
        }

        _hasStorageFake = true;

        services.RemoveAll<InMemoryStorage>();
        services.RemoveAll<IKernStorage>();
        services.AddSingleton(sp =>
        {
            KernStorageOptions options = sp.GetService<KernStorageOptions>() ?? new KernStorageOptions();
            return new InMemoryStorage(options, Time);
        });
        services.AddSingleton<IKernStorage>(static sp => sp.GetRequiredService<InMemoryStorage>());
    }

    private void SwapRealtimeFakes(IServiceCollection services)
    {
        if (!_options.UseFakeRealtime || !HasService<IRealtimeBackplane>(services))
        {
            return;
        }

        _hasRealtimeFake = true;

        services.RemoveAll<InMemoryRealtimeBackplane>();
        services.RemoveAll<IRealtimeBackplane>();
        services.AddSingleton(sp =>
        {
            KernRealtimeOptions options = sp.GetService<KernRealtimeOptions>() ?? new KernRealtimeOptions();
            return new InMemoryRealtimeBackplane(options);
        });
        services.AddSingleton<IRealtimeBackplane>(sp =>
            new RecordingRealtimeBackplane(sp.GetRequiredService<InMemoryRealtimeBackplane>(), _realtimeState));
    }

    private void SwapAuthSessionFakes(IServiceCollection services)
    {
        if (!_options.UseFakeAuthSessions || !HasService<IAuthSessionStore>(services))
        {
            return;
        }

        services.RemoveAll<InMemoryAuthSessionStore>();
        services.RemoveAll<IAuthSessionStore>();
        services.AddSingleton(_ => new InMemoryAuthSessionStore(Time));
        services.AddSingleton<IAuthSessionStore>(static sp => sp.GetRequiredService<InMemoryAuthSessionStore>());

        services.RemoveAll<IXmlRepository>();
        services.AddSingleton<IXmlRepository, InMemoryDataProtectionKeyRepository>();
    }

    private static bool HasService<TService>(IServiceCollection services) =>
        services.Any(static descriptor => descriptor.ServiceType == typeof(TService));

    private static TService CreateFromDescriptor<TService>(IServiceProvider sp, ServiceDescriptor descriptor)
        where TService : class
    {
        if (descriptor.ImplementationInstance is TService instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (TService)descriptor.ImplementationFactory(sp);
        }

        if (descriptor.ImplementationType is not null)
        {
            return (TService)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType);
        }

        throw new InvalidOperationException($"Unable to construct service '{typeof(TService).Name}' from its registration descriptor.");
    }

    private sealed class TestWebApplicationFactory(KernTestApp<TEntryPoint> owner) : WebApplicationFactory<TEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) => owner.ConfigureWebHost(builder);
    }
}
