using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Core.Settings;
using Kern.Core.Settings.Commands;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class SettingsTests
{
    private static readonly GlobalSettingKey<string> _siteName = SettingKey.Global(
        defaultValue: "Kern Default",
        isPublic: true,
        description: "Site display name",
        key: "app.site_name");

    private static readonly UserSettingKey<int> _pageSize = SettingKey.UserOrGlobal(
        defaultValue: 20,
        isPublic: true,
        description: "Items per page",
        validate: static v => v is >= 5 and <= 100 ? null : "Must be between 5 and 100.",
        key: "tasks.page_size");

    private static readonly GlobalSecretSettingKey _webhookToken = SettingKey.GlobalSecret(
        description: "Webhook signing token",
        key: "integrations.webhook_token");

    private static readonly GlobalSettingKey<bool> _undeclared = SettingKey.Global(
        defaultValue: false,
        key: "undeclared.flag");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" app.key")]
    [InlineData("App.Key")]
    [InlineData("app..key")]
    [InlineData("app.key.")]
    [InlineData("app.*")]
    public void TryValidateKey_RejectsInvalidKeys(string? candidate)
    {
        Assert.False(KernSettingsValidation.TryValidateKey(candidate, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Options_CollectValidationErrors_RejectsDuplicatesAndInvalidDefaults()
    {
        GlobalSettingKey<int> badDefault = SettingKey.Global(
            defaultValue: 999,
            validate: static v => v <= 100 ? null : "Must be <= 100.",
            key: "bad.default");

        KernSettingsOptions options = new()
        {
            CacheTtl = TimeSpan.Zero,
        };

        options
            .Register(_siteName)
            .Register(_siteName)
            .Register(badDefault);

        IReadOnlyList<string> errors = options.CollectValidationErrors();
        Assert.Contains(errors, static e => e.Contains("declared more than once", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("default value failed validation", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("CacheTtl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Service_LayeredResolutionOptimisticConcurrencyAndSecretEncryption()
    {
        ServiceCollection services = new();
        services.AddKernCoreSettings(settings => settings.Register([_siteName, _pageSize, _webhookToken]));

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernSettings settings = sp.GetRequiredService<IKernSettings>();
        ISettingStore store = sp.GetRequiredService<ISettingStore>();
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Defaults
        Assert.Equal("Kern Default", await settings.GetAsync(_siteName, ct));
        Assert.Equal(20, await settings.GetForUserAsync(_pageSize, "user-1", ct));
        Assert.Null(await settings.GetSecretAsync(_webhookToken, ct));

        // Validation failure returns typed ValidationFailed
        SettingWriteResult invalid = await settings.SetGlobalAsync(_pageSize, 500, cancellationToken: ct);
        Assert.Equal(SettingWriteStatus.ValidationFailed, invalid.Status);
        Assert.Contains("5 and 100", invalid.Error, StringComparison.Ordinal);

        // Global write + optimistic concurrency CAS
        SettingWriteResult v1 = await settings.SetGlobalAsync(_pageSize, 50, expectedVersion: 0, actorId: "admin-1", cancellationToken: ct);
        Assert.True(v1.Succeeded);
        Assert.Equal(1, v1.Version);
        Assert.Equal(50, await settings.GetForUserAsync(_pageSize, "user-1", ct));

        SettingWriteResult staleConflict = await settings.SetGlobalAsync(_pageSize, 75, expectedVersion: 0, cancellationToken: ct);
        Assert.Equal(SettingWriteStatus.Conflict, staleConflict.Status);
        Assert.Equal(1, staleConflict.Version);

        // User override wins over global; reset falls back to global
        SettingWriteResult userV1 = await settings.SetForUserAsync(_pageSize, "user-1", 10, cancellationToken: ct);
        Assert.True(userV1.Succeeded);
        Assert.Equal(10, await settings.GetForUserAsync(_pageSize, "user-1", ct));
        Assert.Equal(50, await settings.GetForUserAsync(_pageSize, "user-2", ct));

        Assert.True(await settings.ResetForUserAsync(_pageSize, "user-1", ct));
        Assert.Equal(50, await settings.GetForUserAsync(_pageSize, "user-1", ct));

        // Secret is encrypted at rest and never exposed in GetPublicValuesAsync
        SettingWriteResult secretSaved = await settings.SetSecretAsync(_webhookToken, "super-secret-value-123", cancellationToken: ct);
        Assert.True(secretSaved.Succeeded);

        SettingRecord? rawSecretRow = await store.GetAsync(_webhookToken.Key, SettingScope.Global, string.Empty, ct);
        Assert.NotNull(rawSecretRow);
        Assert.True(rawSecretRow.IsEncrypted);
        Assert.DoesNotContain("super-secret-value-123", rawSecretRow.ValueJson, StringComparison.Ordinal);
        Assert.Equal("super-secret-value-123", await settings.GetSecretAsync(_webhookToken, ct));

        IReadOnlyDictionary<string, object?> publicValues = await settings.GetPublicValuesAsync("user-1", ct);
        Assert.True(publicValues.ContainsKey(_siteName.Key));
        Assert.True(publicValues.ContainsKey(_pageSize.Key));
        Assert.False(publicValues.ContainsKey(_webhookToken.Key));

        // Undeclared key throws loudly
        await Assert.ThrowsAsync<ArgumentException>(async () => await settings.GetAsync(_undeclared, ct));
    }

    [Fact]
    public async Task Service_TelemetryNeverLeaksValuesOrUserIds()
    {
        ConcurrentQueue<Activity> activities = new();
        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static s => s.Name == KernDiagnostics.SettingsName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);

        ConcurrentQueue<string> metricKeys = new();
        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == KernDiagnostics.SettingsName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "kern.setting.key" && tag.Value is string key)
                {
                    metricKeys.Enqueue(key);
                }
            }
        });
        meterListener.Start();

        ServiceCollection services = new();
        services.AddKernCoreSettings(s => s.Register([_siteName, _webhookToken]));
        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernSettings settings = sp.GetRequiredService<IKernSettings>();

        _ = await settings.SetSecretAsync(_webhookToken, "top-secret-token", actorId: "pii-actor@example.com", cancellationToken: TestContext.Current.CancellationToken);
        _ = await settings.GetSecretAsync(_webhookToken, TestContext.Current.CancellationToken);

        Assert.Contains(_webhookToken.Key, metricKeys);
        Assert.DoesNotContain(activities, static a => a.TagObjects.Any(static t =>
            t.Value?.ToString()?.Contains("top-secret-token", StringComparison.Ordinal) == true
            || t.Value?.ToString()?.Contains("pii-actor", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task CliCommands_MaskSecretsAndRequireStdinForSecretWrites()
    {
        KernOptions options = new()
        {
            AppName = "Settings CLI Test",
            EnableStaticAssets = false,
            ConfigureServices = services => services.AddKernCoreSettings(s => s.Register([_siteName, _pageSize, _webhookToken])),
        };

        await using WebApplication app = KernApp.Build([], options);
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernCommandContext CreateContext(IReadOnlyList<string> args, TestConsole console) =>
            new(app, args, console, [], TimeProvider.System, options);

        TestConsole console = new();
        Assert.Equal(0, await new SettingsSetCommand().ExecuteAsync(CreateContext([_siteName.Key, "New Name"], console), ct));

        // Positional secret arg MUST be refused (Rule 14)
        Assert.Equal(1, await new SettingsSetCommand().ExecuteAsync(CreateContext([_webhookToken.Key, "plaintext-leak"], console), ct));

        // Secret via --stdin succeeds and is masked on get and list
        using StringReader stdin = new("piped-secret-token\n");
        Assert.Equal(0, await new SettingsSetCommand(stdin).ExecuteAsync(CreateContext([_webhookToken.Key, "--stdin"], console), ct));

        TestConsole getConsole = new();
        Assert.Equal(0, await new SettingsGetCommand().ExecuteAsync(CreateContext([_webhookToken.Key], getConsole), ct));
        Assert.Contains(KernSettingsValidation.MaskedSecretValue, getConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("piped-secret-token", getConsole.Output, StringComparison.Ordinal);

        TestConsole listConsole = new();
        Assert.Equal(0, await new SettingsListCommand().ExecuteAsync(CreateContext([], listConsole), ct));
        Assert.Contains(_siteName.Key, listConsole.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("piped-secret-token", listConsole.Output, StringComparison.Ordinal);

        // Reset works; unknown key fails
        Assert.Equal(0, await new SettingsResetCommand().ExecuteAsync(CreateContext([_siteName.Key], console), ct));
        Assert.Equal(1, await new SettingsGetCommand().ExecuteAsync(CreateContext(["unknown.key"], console), ct));
    }
}
