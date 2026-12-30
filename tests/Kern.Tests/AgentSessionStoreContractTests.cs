using System.Text.Json;
using Kern.AI;
using Kern.AI.Stores;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class AgentSessionStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _inMemoryStore = "in-memory";
    private const string _postgresStore = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _blankValues = ["", "   "];

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task SaveAndGet_InsertsFirstVersionAndPreservesExactPayloadAndTimestamps(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAgentSessionStore store = harness.Store;

        const string sessionId = "sess-insert-1";
        const string agentName = "support.assistant";
        const string stateJson = "{\"messages\":[{\"role\":\"user\",\"text\":\"hello\"}],\"turn\":1}";

        Assert.Null(await store.GetAsync(sessionId, ct));

        AgentSessionSaveResult inserted = await store.SaveAsync(sessionId, agentName, stateJson, expectedVersion: 0, ct);
        Assert.True(inserted.Saved);
        Assert.Equal(1, inserted.Version);
        Assert.False(inserted.Conflict);

        AgentSessionRecord? stored = await store.GetAsync(sessionId, ct);
        Assert.NotNull(stored);
        Assert.Equal(sessionId, stored.SessionId);
        Assert.Equal(agentName, stored.AgentName);
        Assert.Equal(1, stored.Version);
        Assert.Equal(_fixedNow, stored.CreatedAt);
        Assert.Equal(_fixedNow, stored.UpdatedAt);
        AssertJsonEqual(stateJson, stored.StateJson);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task Save_DuplicateInsert_ReturnsConflictWithoutOverwriting(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAgentSessionStore store = harness.Store;

        const string sessionId = "sess-dup-1";
        const string originalState = "{\"attempt\":1}";

        AgentSessionSaveResult first = await store.SaveAsync(sessionId, "agent.alpha", originalState, expectedVersion: 0, ct);
        Assert.True(first.Saved);
        Assert.Equal(1, first.Version);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(10));

        AgentSessionSaveResult duplicate = await store.SaveAsync(sessionId, "agent.beta", "{\"attempt\":2}", expectedVersion: 0, ct);
        Assert.False(duplicate.Saved);
        Assert.True(duplicate.Conflict);
        Assert.Equal(1, duplicate.Version);

        AgentSessionRecord? stored = await store.GetAsync(sessionId, ct);
        Assert.NotNull(stored);
        Assert.Equal("agent.alpha", stored.AgentName);
        Assert.Equal(1, stored.Version);
        Assert.Equal(_fixedNow, stored.UpdatedAt);
        AssertJsonEqual(originalState, stored.StateJson);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task Save_UpdateWithMatchingVersion_IncrementsVersionAndUpdatesTimestamp(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAgentSessionStore store = harness.Store;

        const string sessionId = "sess-update-1";
        Assert.True((await store.SaveAsync(sessionId, "agent.alpha", "{\"step\":1}", expectedVersion: 0, ct)).Saved);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(3));
        const string updatedState = "{\"step\":2,\"done\":true}";

        AgentSessionSaveResult updated = await store.SaveAsync(sessionId, "agent.alpha", updatedState, expectedVersion: 1, ct);
        Assert.True(updated.Saved);
        Assert.False(updated.Conflict);
        Assert.Equal(2, updated.Version);

        AgentSessionRecord? stored = await store.GetAsync(sessionId, ct);
        Assert.NotNull(stored);
        Assert.Equal(2, stored.Version);
        Assert.Equal(_fixedNow, stored.CreatedAt);
        Assert.Equal(_fixedNow + TimeSpan.FromMinutes(3), stored.UpdatedAt);
        AssertJsonEqual(updatedState, stored.StateJson);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task Save_StaleUpdateAndMissingUpdate_ReturnConflictWithoutModifyingStore(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAgentSessionStore store = harness.Store;

        AgentSessionSaveResult missing = await store.SaveAsync("sess-missing", "agent.alpha", "{\"x\":1}", expectedVersion: 1, ct);
        Assert.False(missing.Saved);
        Assert.True(missing.Conflict);
        Assert.Equal(0, missing.Version);
        Assert.Null(await store.GetAsync("sess-missing", ct));

        const string sessionId = "sess-stale-1";
        Assert.True((await store.SaveAsync(sessionId, "agent.alpha", "{\"v\":1}", expectedVersion: 0, ct)).Saved);
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(5));
        Assert.True((await store.SaveAsync(sessionId, "agent.alpha", "{\"v\":2}", expectedVersion: 1, ct)).Saved);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(5));
        AgentSessionSaveResult stale = await store.SaveAsync(sessionId, "agent.beta", "{\"v\":999}", expectedVersion: 1, ct);
        Assert.False(stale.Saved);
        Assert.True(stale.Conflict);
        Assert.Equal(2, stale.Version);

        AgentSessionRecord? stored = await store.GetAsync(sessionId, ct);
        Assert.NotNull(stored);
        Assert.Equal("agent.alpha", stored.AgentName);
        Assert.Equal(2, stored.Version);
        Assert.Equal(_fixedNow + TimeSpan.FromSeconds(5), stored.UpdatedAt);
        AssertJsonEqual("{\"v\":2}", stored.StateJson);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task ListAsync_OrdersByUpdatedDescThenSessionIdAscFiltersByAgentAndRespectsLimit(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAgentSessionStore store = harness.Store;

        // Seed two sessions at the same timestamp to verify SessionId ASC tie-breaking.
        Assert.True((await store.SaveAsync("sess-b", "agent.alpha", "{\"secret\":\"s-b\"}", 0, ct)).Saved);
        Assert.True((await store.SaveAsync("sess-a", "agent.alpha", "{\"secret\":\"s-a\"}", 0, ct)).Saved);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(10));
        Assert.True((await store.SaveAsync("sess-c", "agent.beta", "{\"secret\":\"s-c\"}", 0, ct)).Saved);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(10));
        Assert.True((await store.SaveAsync("sess-b", "agent.alpha", "{\"secret\":\"s-b2\"}", 1, ct)).Saved);

        IReadOnlyList<AgentSessionSummary> all = await store.ListAsync(agentName: null, limit: 10, ct);
        AssertSessionIds(all, "sess-b", "sess-c", "sess-a");
        Assert.Null(typeof(AgentSessionSummary).GetProperty("StateJson"));

        // Verify tie-breaking when two sessions share the newest UpdatedAt.
        Assert.True((await store.SaveAsync("sess-a", "agent.alpha", "{\"secret\":\"s-a2\"}", 1, ct)).Saved);
        IReadOnlyList<AgentSessionSummary> tied = await store.ListAsync(agentName: null, limit: 10, ct);
        AssertSessionIds(tied, "sess-a", "sess-b", "sess-c");

        IReadOnlyList<AgentSessionSummary> limited = await store.ListAsync(agentName: null, limit: 2, ct);
        AssertSessionIds(limited, "sess-a", "sess-b");

        IReadOnlyList<AgentSessionSummary> filtered = await store.ListAsync(agentName: "agent.alpha", limit: 10, ct);
        AssertSessionIds(filtered, "sess-a", "sess-b");
        Assert.All(filtered, static summary => Assert.Equal("agent.alpha", summary.AgentName));

        IReadOnlyList<AgentSessionSummary> betaOnly = await store.ListAsync(agentName: "agent.beta", limit: 10, ct);
        AgentSessionSummary singleBeta = Assert.Single(betaOnly);
        Assert.Equal("sess-c", singleBeta.SessionId);
        Assert.Equal(1, singleBeta.Version);

        Assert.Empty(await store.ListAsync(agentName: "agent.missing", limit: 10, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task DeleteAsync_RemovesSessionAndReturnsFalseWhenAbsent(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAgentSessionStore store = harness.Store;

        const string sessionId = "sess-delete-1";
        Assert.False(await store.DeleteAsync(sessionId, ct));

        Assert.True((await store.SaveAsync(sessionId, "agent.alpha", "{\"ok\":true}", 0, ct)).Saved);
        Assert.NotNull(await store.GetAsync(sessionId, ct));

        Assert.True(await store.DeleteAsync(sessionId, ct));
        Assert.False(await store.DeleteAsync(sessionId, ct));
        Assert.Null(await store.GetAsync(sessionId, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task EnsureSchemaAsync_ConcurrentCallsSucceed(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct, ensureSchema: false);

        Task[] calls =
        [
            harness.Store.EnsureSchemaAsync(ct),
            harness.Store.EnsureSchemaAsync(ct),
            harness.Store.EnsureSchemaAsync(ct),
            harness.Store.EnsureSchemaAsync(ct),
            harness.Store.EnsureSchemaAsync(ct),
        ];

        await Task.WhenAll(calls);

        AgentSessionSaveResult saved = await harness.Store.SaveAsync("sess-concurrent-schema", "agent.alpha", "{}", 0, ct);
        Assert.True(saved.Saved);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task StoreMethods_RejectBadInputs(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAgentSessionStore store = harness.Store;

        foreach (string blank in _blankValues)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync(blank, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(blank, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(blank, "agent.alpha", "{}", 0, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync("sess-bad", blank, "{}", 0, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync("sess-bad", "agent.alpha", blank, 0, ct));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveAsync("sess-bad", "agent.alpha", "{}", -1, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListAsync(agentName: null, limit: 0, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListAsync(agentName: null, limit: -5, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task SaveAndGet_PreservesFirstTypeDiscriminatorPropertyOrder(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);

        const string polymorphicJson = """{"$type":"toolApproval","a":1,"callId":"c1"}""";
        AgentSessionSaveResult saved = await harness.Store.SaveAsync("session-order", "assistant", polymorphicJson, expectedVersion: 0, ct);
        Assert.True(saved.Saved);

        AgentSessionRecord? loaded = await harness.Store.GetAsync("session-order", ct);
        Assert.NotNull(loaded);

        using JsonDocument document = JsonDocument.Parse(loaded.StateJson);
        JsonProperty firstProperty = document.RootElement.EnumerateObject().First();
        Assert.Equal("$type", firstProperty.Name);
        Assert.Equal("toolApproval", firstProperty.Value.GetString());
    }

    private static async Task<StoreHarness> CreateStoreAsync(
        string storeKind,
        CancellationToken ct,
        bool ensureSchema = true)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(storeKind, _inMemoryStore, StringComparison.Ordinal))
        {
            InMemoryAgentSessionStore inMemory = new(timeProvider);
            if (ensureSchema)
            {
                await inMemory.EnsureSchemaAsync(ct);
            }

            return new StoreHarness(inMemory, timeProvider, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                GetAdminConnectionString(),
                cancellationToken: ct);
            PostgresAgentSessionStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);

            if (ensureSchema)
            {
                await postgres.EnsureSchemaAsync(ct);
            }

            return new StoreHarness(postgres, timeProvider, postgres, database);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown agent session store kind.");
    }

    private static void AssertSessionIds(IReadOnlyList<AgentSessionSummary> summaries, params string[] expected) =>
        Assert.Equal(expected, summaries.Select(static s => s.SessionId));

    private static void AssertJsonEqual(string expectedJson, string actualJson)
    {
        using JsonDocument expected = JsonDocument.Parse(expectedJson);
        using JsonDocument actual = JsonDocument.Parse(actualJson);
        Assert.True(
            JsonElement.DeepEquals(expected.RootElement, actual.RootElement),
            $"Expected JSON '{expectedJson}' but got '{actualJson}'.");
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class StoreHarness(
        IAgentSessionStore store,
        FakeTimeProvider timeProvider,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public IAgentSessionStore Store { get; } = store;

        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public async ValueTask DisposeAsync()
        {
            if (storeDisposable is not null)
            {
                await storeDisposable.DisposeAsync();
            }

            if (databaseDisposable is not null)
            {
                await databaseDisposable.DisposeAsync();
            }
        }
    }
}
