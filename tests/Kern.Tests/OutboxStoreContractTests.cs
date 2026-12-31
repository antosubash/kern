using System.Data;
using System.Data.Common;
using Kern.Data.Outbox;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Kern.Tests;

public sealed class OutboxStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryOutboxStore_SatisfiesSharedContract()
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryOutboxStore store = new(timeProvider);

        await RunContractSuiteAsync(
            store,
            timeProvider,
            beginTransactionAsync: _ => ValueTask.FromResult<DbTransaction>(store.BeginTransaction()),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PostgresOutboxStore_SatisfiesSharedContract()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PostgresOutboxStore store = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true);

        await using NpgsqlConnection txConnection = new(database.ConnectionString);
        await txConnection.OpenAsync(cancellationToken);

        await RunContractSuiteAsync(
            store,
            timeProvider,
            beginTransactionAsync: async ct => await txConnection.BeginTransactionAsync(ct),
            cancellationToken);
    }

    [Fact]
    public async Task Stores_RefuseUnknownTransactionType()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        InMemoryOutboxStore inMemory = new(new FakeTimeProvider(_fixedNow));
        using FakeForeignTransaction foreignTx = new();
        OutboxEnqueueRequest request = new("job", """{"id":1}""");

        await Assert.ThrowsAsync<ArgumentException>(
            () => inMemory.InsertAsync(request, foreignTx, cancellationToken));

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);
        await using PostgresOutboxStore postgres = new(
            database.ConnectionString,
            new FakeTimeProvider(_fixedNow),
            useClientClock: true);

        await Assert.ThrowsAsync<ArgumentException>(
            () => postgres.InsertAsync(request, foreignTx, cancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("InvalidUpper")]
    [InlineData("1bad")]
    [InlineData("bad kind")]
    public void Validator_RejectsInvalidKind(string kind)
    {
        KernOutboxOptions options = new();
        Assert.ThrowsAny<ArgumentException>(
            () => KernOutboxValidator.ValidateEnqueueRequest(
                new OutboxEnqueueRequest(kind, """{"ok":true}"""),
                options));
    }

    [Fact]
    public void Validator_RejectsBadPayloadDedupAndBounds()
    {
        KernOutboxOptions options = new()
        {
            MaxKindLength = 16,
            MaxDedupKeyLength = 32,
            MaxPayloadBytes = 128,
        };

        Assert.Throws<ArgumentException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest(new string('a', 17), """{"ok":true}"""),
            options));

        Assert.Throws<ArgumentException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest("job", "   "),
            options));

        Assert.Throws<ArgumentException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest("job", "{not-json"),
            options));

        string oversizedJson = $"{{\"data\":\"{new string('x', 200)}\"}}";
        Assert.Throws<ArgumentException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest("job", oversizedJson),
            options));

        Assert.Throws<ArgumentException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest("job", """{"ok":true}""", DedupKey: "   "),
            options));

        Assert.Throws<ArgumentException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest("job", """{"ok":true}""", DedupKey: new string('k', 33)),
            options));

        Assert.Throws<ArgumentException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest("job", """{"ok":true}""", DedupKey: "key\r\ninjected"),
            options));

        Assert.Throws<ArgumentOutOfRangeException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest("job", """{"ok":true}""", MaxAttempts: 0),
            options));

        Assert.Throws<ArgumentOutOfRangeException>(() => KernOutboxValidator.ValidateEnqueueRequest(
            new OutboxEnqueueRequest("job", """{"ok":true}""", Delay: TimeSpan.FromSeconds(-1)),
            options));
    }

    private static async Task RunContractSuiteAsync(
        IOutboxStore store,
        FakeTimeProvider timeProvider,
        Func<CancellationToken, ValueTask<DbTransaction>> beginTransactionAsync,
        CancellationToken cancellationToken)
    {
        await store.EnsureSchemaAsync(cancellationToken);

        OutboxStats initial = await store.GetStatsAsync(cancellationToken);
        Assert.Equal(new OutboxStats(0, 0, 0, 0, 0), initial);

        // 1. Rolled-back transaction persists nothing and frees the dedup key.
        await using (DbTransaction rolledBack = await beginTransactionAsync(cancellationToken))
        {
            OutboxEnqueueResult staged = await store.InsertAsync(
                new OutboxEnqueueRequest("job", """{"step":"rollback"}""", DedupKey: "tx-dedup-1"),
                rolledBack,
                cancellationToken);
            Assert.True(staged.Enqueued);
            await rolledBack.RollbackAsync(cancellationToken);
        }

        Assert.Equal(new OutboxStats(0, 0, 0, 0, 0), await store.GetStatsAsync(cancellationToken));

        // 2. Committed transaction persists the message and deduplicates duplicates.
        long committedId;
        await using (DbTransaction committed = await beginTransactionAsync(cancellationToken))
        {
            OutboxEnqueueResult first = await store.InsertAsync(
                new OutboxEnqueueRequest("job", """{"step":"commit"}""", DedupKey: "tx-dedup-1", MaxAttempts: 2),
                committed,
                cancellationToken);
            OutboxEnqueueResult duplicate = await store.InsertAsync(
                new OutboxEnqueueRequest("job", """{"step":"dup"}""", DedupKey: "tx-dedup-1", MaxAttempts: 2),
                committed,
                cancellationToken);

            Assert.True(first.Enqueued);
            Assert.NotNull(first.Id);
            Assert.False(duplicate.Enqueued);
            Assert.Null(duplicate.Id);
            committedId = first.Id.Value;

            await committed.CommitAsync(cancellationToken);
        }

        Assert.Equal(new OutboxStats(1, 0, 0, 0, 0), await store.GetStatsAsync(cancellationToken));

        // 3. Fenced claim, stale-lease reclaim, and stale-worker ack/fail rejection.
        IReadOnlyList<OutboxClaimedMessage> firstClaim = await store.ClaimBatchAsync(
            batchSize: 10,
            leaseDuration: TimeSpan.FromSeconds(30),
            workerId: "worker-a",
            cancellationToken);
        OutboxClaimedMessage claimA = Assert.Single(firstClaim);
        Assert.Equal(committedId, claimA.Id);
        Assert.Equal(1, claimA.Attempts);
        Assert.Equal(new OutboxStats(0, 0, 1, 0, 0), await store.GetStatsAsync(cancellationToken));

        Assert.False(await store.AckAsync(claimA.Id, Guid.NewGuid(), cancellationToken));

        // Advance past lease expiry so worker-b reclaims the stale message.
        timeProvider.Advance(TimeSpan.FromSeconds(31));
        IReadOnlyList<OutboxClaimedMessage> secondClaim = await store.ClaimBatchAsync(
            batchSize: 10,
            leaseDuration: TimeSpan.FromSeconds(30),
            workerId: "worker-b",
            cancellationToken);
        OutboxClaimedMessage claimB = Assert.Single(secondClaim);
        Assert.Equal(claimA.Id, claimB.Id);
        Assert.NotEqual(claimA.LeaseToken, claimB.LeaseToken);
        Assert.Equal(2, claimB.Attempts);

        // Stale worker-a can no longer ack or fail once worker-b holds the new fence token.
        Assert.False(await store.AckAsync(claimA.Id, claimA.LeaseToken, cancellationToken));
        Assert.False(await store.FailAsync(
            claimA.Id,
            claimA.LeaseToken,
            "StaleError",
            errorMessage: null,
            retryDelay: TimeSpan.FromSeconds(5),
            deadLetter: false,
            cancellationToken));

        // 4. Retry scheduling delays re-claim until backoff elapses.
        Assert.True(await store.FailAsync(
            claimB.Id,
            claimB.LeaseToken,
            "TransientError",
            errorMessage: "temporary",
            retryDelay: TimeSpan.FromSeconds(20),
            deadLetter: false,
            cancellationToken));
        Assert.Equal(new OutboxStats(0, 1, 0, 0, 0), await store.GetStatsAsync(cancellationToken));
        Assert.Empty(await store.ClaimBatchAsync(10, TimeSpan.FromSeconds(30), "worker-c", cancellationToken));

        timeProvider.Advance(TimeSpan.FromSeconds(21));
        OutboxClaimedMessage claimC = Assert.Single(
            await store.ClaimBatchAsync(10, TimeSpan.FromSeconds(30), "worker-c", cancellationToken));
        Assert.True(await store.AckAsync(claimC.Id, claimC.LeaseToken, cancellationToken));
        Assert.Equal(new OutboxStats(0, 0, 0, 1, 0), await store.GetStatsAsync(cancellationToken));

        // Dedup key remains effective after dispatch until pruned.
        OutboxEnqueueResult postDispatchDup = await store.InsertAsync(
            new OutboxEnqueueRequest("job", """{"step":"after"}""", DedupKey: "tx-dedup-1"),
            transaction: null,
            cancellationToken);
        Assert.False(postDispatchDup.Enqueued);

        // 5. Dead-letter path.
        OutboxEnqueueResult dlqInsert = await store.InsertAsync(
            new OutboxEnqueueRequest("mail", """{"step":"dlq"}""", MaxAttempts: 1),
            transaction: null,
            cancellationToken);
        OutboxClaimedMessage dlqClaim = Assert.Single(
            await store.ClaimBatchAsync(10, TimeSpan.FromSeconds(30), "worker-d", cancellationToken));
        Assert.Equal(dlqInsert.Id, dlqClaim.Id);
        Assert.True(await store.FailAsync(
            dlqClaim.Id,
            dlqClaim.LeaseToken,
            "PermanentError",
            errorMessage: null,
            retryDelay: TimeSpan.Zero,
            deadLetter: true,
            cancellationToken));
        Assert.Equal(new OutboxStats(0, 0, 0, 1, 1), await store.GetStatsAsync(cancellationToken));

        // 6. Pruning deletes only dispatched rows older than maxAge.
        Assert.Equal(0, await store.PruneDispatchedAsync(TimeSpan.FromHours(1), cancellationToken));
        timeProvider.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await store.PruneDispatchedAsync(TimeSpan.FromHours(1), cancellationToken));
        Assert.Equal(new OutboxStats(0, 0, 0, 0, 1), await store.GetStatsAsync(cancellationToken));

        // After pruning, dedup key can be reused.
        OutboxEnqueueResult reused = await store.InsertAsync(
            new OutboxEnqueueRequest("job", """{"step":"reused"}""", DedupKey: "tx-dedup-1"),
            transaction: null,
            cancellationToken);
        Assert.True(reused.Enqueued);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class FakeForeignTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }
}
