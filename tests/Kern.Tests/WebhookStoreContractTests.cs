using Kern.Core.Webhooks;
using Kern.Data.Testing;
using Kern.Data.Webhooks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Kern.Tests;

public sealed class WebhookStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryStore = "memory";
    private const string _postgresStore = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 1, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    public async Task EndpointCrud_EncryptsSecretAndFiltersSubscriptions(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWebhookStore store = harness.Store;
        Assert.Equal(storeKind, store.DriverName);

        const string secret = "whsec_super_secret_contract_value";
        WebhookEndpointRecord created = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration(
                "https://hooks.example.com/tasks?token=should-redact",
                secret,
                ["task.completed", "task.created"]),
            ct);

        Assert.True(created.Enabled);
        Assert.Equal(0, created.ConsecutiveFailures);
        Assert.DoesNotContain("should-redact", created.ToString(), StringComparison.Ordinal);

        WebhookEndpointRecord? fetched = await store.GetEndpointAsync(created.Id, ct);
        Assert.NotNull(fetched);
        Assert.Equal(created.Id, fetched.Id);
        Assert.Equal(["task.completed", "task.created"], fetched.EventTypes);

        WebhookEndpointWithSecret? withSecret = await store.GetEndpointWithSecretAsync(created.Id, ct);
        Assert.NotNull(withSecret);
        Assert.Equal(secret, withSecret.Secret);
        Assert.DoesNotContain(secret, withSecret.ToString(), StringComparison.Ordinal);

        if (storeKind == _postgresStore)
        {
            await using NpgsqlConnection conn = new(harness.ConnectionString!);
            await conn.OpenAsync(ct);
            await using NpgsqlCommand cmd = new(
                "SELECT secret_protected FROM kern_webhook_endpoints WHERE id = @id;",
                conn);
            cmd.Parameters.AddWithValue("id", created.Id);
            string? stored = (string?)await cmd.ExecuteScalarAsync(ct);
            Assert.NotNull(stored);
            Assert.NotEqual(secret, stored);
            Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
        }

        WebhookEndpointRecord wildcard = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration(
                "https://audit.example.com/events",
                "whsec_wildcard_secret",
                ["*"]),
            ct);

        WebhookEndpointRecord disabled = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration(
                "https://disabled.example.com/events",
                "whsec_disabled_secret",
                ["task.completed"],
                Enabled: false),
            ct);

        IReadOnlyList<WebhookEndpointRecord> matching = await store.ListSubscribedEndpointsAsync("task.completed", ct);
        Assert.Equal(2, matching.Count);
        Assert.Contains(matching, e => e.Id == created.Id);
        Assert.Contains(matching, e => e.Id == wildcard.Id);
        Assert.DoesNotContain(matching, e => e.Id == disabled.Id);

        IReadOnlyList<WebhookEndpointRecord> onlyEnabled = await store.ListEndpointsAsync(includeDisabled: false, limit: 50, ct);
        Assert.Equal(2, onlyEnabled.Count);

        IReadOnlyList<WebhookEndpointRecord> all = await store.ListEndpointsAsync(includeDisabled: true, limit: 50, ct);
        Assert.Equal(3, all.Count);

        Assert.True(await store.DeleteEndpointAsync(created.Id, ct));
        Assert.False(await store.DeleteEndpointAsync(created.Id, ct));
        Assert.Null(await store.GetEndpointAsync(created.Id, ct));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    public async Task RecordAttempt_TracksRetriesResetsOnSuccessAndAutoDisables(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWebhookStore store = harness.Store;

        WebhookEndpointRecord endpoint = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/retry", "whsec_retry_secret", ["task.completed"]),
            ct);

        Guid delivery1 = Guid.CreateVersion7();
        _ = await store.CreateDeliveryAsync(new WebhookDeliveryWorkItem(delivery1, endpoint.Id, "task.completed", 5), ct);

        WebhookDeliveryRecord? firstFail = await store.RecordAttemptAsync(
            delivery1,
            new WebhookDeliveryAttemptResult(503, 45.2, Succeeded: false, ErrorType: "http 503 <secret>!"),
            nextAttemptAt: _fixedNow.AddSeconds(15),
            markTerminalFailure: false,
            autoDisableThreshold: 3,
            ct);
        Assert.NotNull(firstFail);
        Assert.Equal(WebhookDeliveryStatus.Retrying, firstFail.Status);
        Assert.Equal(1, firstFail.Attempts);
        Assert.Equal("http503secret", firstFail.LastErrorType);

        WebhookEndpointRecord? afterFirstFail = await store.GetEndpointAsync(endpoint.Id, ct);
        Assert.NotNull(afterFirstFail);
        Assert.True(afterFirstFail.Enabled);
        Assert.Equal(1, afterFirstFail.ConsecutiveFailures);

        // Success resets consecutive failure count.
        WebhookDeliveryRecord? succeeded = await store.RecordAttemptAsync(
            delivery1,
            new WebhookDeliveryAttemptResult(200, 18.0, Succeeded: true, ErrorType: null),
            nextAttemptAt: null,
            markTerminalFailure: false,
            autoDisableThreshold: 3,
            ct);
        Assert.NotNull(succeeded);
        Assert.Equal(WebhookDeliveryStatus.Delivered, succeeded.Status);
        Assert.Equal(2, succeeded.Attempts);
        Assert.NotNull(succeeded.DeliveredAt);
        Assert.Null(succeeded.LastErrorType);

        WebhookEndpointRecord? afterSuccess = await store.GetEndpointAsync(endpoint.Id, ct);
        Assert.NotNull(afterSuccess);
        Assert.Equal(0, afterSuccess.ConsecutiveFailures);

        // Three consecutive failures trigger auto-disable atomically.
        Guid delivery2 = Guid.CreateVersion7();
        _ = await store.CreateDeliveryAsync(new WebhookDeliveryWorkItem(delivery2, endpoint.Id, "task.completed", 5), ct);
        _ = await store.RecordAttemptAsync(delivery2, new WebhookDeliveryAttemptResult(500, 10, false, "http_500"), _fixedNow.AddSeconds(15), false, 3, ct);
        _ = await store.RecordAttemptAsync(delivery2, new WebhookDeliveryAttemptResult(500, 10, false, "http_500"), _fixedNow.AddSeconds(30), false, 3, ct);
        WebhookDeliveryRecord? thirdFail = await store.RecordAttemptAsync(
            delivery2,
            new WebhookDeliveryAttemptResult(500, 10, false, "http_500"),
            nextAttemptAt: _fixedNow.AddSeconds(60),
            markTerminalFailure: false,
            autoDisableThreshold: 3,
            ct);

        Assert.NotNull(thirdFail);
        Assert.Equal(WebhookDeliveryStatus.Disabled, thirdFail.Status);
        Assert.Null(thirdFail.NextAttemptAt);

        WebhookEndpointRecord? disabledEndpoint = await store.GetEndpointAsync(endpoint.Id, ct);
        Assert.NotNull(disabledEndpoint);
        Assert.False(disabledEndpoint.Enabled);
        Assert.Equal(3, disabledEndpoint.ConsecutiveFailures);
        Assert.Equal("auto_disabled_max_failures", disabledEndpoint.DisabledReason);
        Assert.NotNull(disabledEndpoint.DisabledAt);

        // Re-enabling clears failure counter and disable metadata.
        Assert.True(await store.SetEndpointEnabledAsync(endpoint.Id, enabled: true, cancellationToken: ct));
        WebhookEndpointRecord? reenabled = await store.GetEndpointAsync(endpoint.Id, ct);
        Assert.NotNull(reenabled);
        Assert.True(reenabled.Enabled);
        Assert.Equal(0, reenabled.ConsecutiveFailures);
        Assert.Null(reenabled.DisabledAt);
        Assert.Null(reenabled.DisabledReason);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    public async Task BadInputs_AreRejectedStrictly(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWebhookStore store = harness.Store;

        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("", "whsec_valid", ["task.completed"]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("not-a-url", "whsec_valid", ["task.completed"]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("http://hooks.example.com/insecure", "whsec_valid", ["task.completed"]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://user:pass@hooks.example.com/hook", "whsec_valid", ["task.completed"]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/" + new string('a', 2050), "whsec_valid", ["task.completed"]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/hook", " ", ["task.completed"]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/hook", "whsec_bad\nsecret", ["task.completed"]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/hook", new string('s', 513), ["task.completed"]), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/hook", "whsec_valid", []), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/hook", "whsec_valid", ["BAD EVENT"]), ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateDeliveryAsync(
            new WebhookDeliveryWorkItem(Guid.CreateVersion7(), Guid.CreateVersion7(), "task.completed", 3), ct));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    public async Task DeleteEndpoint_CascadesDeliveries(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWebhookStore store = harness.Store;

        WebhookEndpointRecord endpoint = await store.CreateEndpointAsync(
            new WebhookEndpointRegistration("https://hooks.example.com/cascade", "whsec_cascade", ["task.completed"]),
            ct);
        Guid deliveryId = Guid.CreateVersion7();
        _ = await store.CreateDeliveryAsync(new WebhookDeliveryWorkItem(deliveryId, endpoint.Id, "task.completed", 3), ct);

        Assert.NotNull(await store.GetDeliveryAsync(deliveryId, ct));
        Assert.True(await store.DeleteEndpointAsync(endpoint.Id, ct));
        Assert.Null(await store.GetDeliveryAsync(deliveryId, ct));
    }

    private static async Task<StoreHarness> CreateStoreAsync(string storeKind, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        EphemeralDataProtectionProvider dataProtection = new();

        if (storeKind == _memoryStore)
        {
            return new StoreHarness(
                new InMemoryWebhookStore(timeProvider, dataProtection, allowInsecureHttp: false),
                database: null);
        }

        string adminConnectionString = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL")
            ?? _defaultPostgresConnectionString;
        KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(adminConnectionString, cancellationToken: ct);
        PostgresWebhookStore store = new(database.ConnectionString, timeProvider, dataProtection, useClientClock: true, allowInsecureHttp: false);
        await store.EnsureSchemaAsync(ct);
        return new StoreHarness(store, database);
    }

    private sealed class StoreHarness(IWebhookStore store, KernPostgresTestDatabase? database) : IAsyncDisposable
    {
        public IWebhookStore Store { get; } = store;

        public string? ConnectionString => database?.ConnectionString;

        public async ValueTask DisposeAsync()
        {
            if (Store is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }

            if (database is not null)
            {
                await database.DisposeAsync();
            }
        }
    }
}
