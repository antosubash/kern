using Kern.Data.Testing;
using Kern.Storage;
using Kern.Storage.Uploads;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class PendingUploadStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _baseNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryPendingUploadStore_SatisfiesSharedContract()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_baseNow);
        InMemoryPendingUploadStore store = new(timeProvider);

        await RunContractSuiteAsync(store, timeProvider, ct);
    }

    [Fact]
    public async Task PostgresPendingUploadStore_SatisfiesSharedContract()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        FakeTimeProvider timeProvider = new(_baseNow);
        await using PostgresPendingUploadStore store = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true);

        await RunContractSuiteAsync(store, timeProvider, ct);
    }

    private static async Task RunContractSuiteAsync(
        IPendingUploadStore store,
        FakeTimeProvider timeProvider,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);

        Guid uploadId = Guid.CreateVersion7();
        PendingUploadRecord created = new(
            UploadId: uploadId,
            ObjectKey: $"uploads/{uploadId:N}/report.pdf",
            SafeFileName: "report.pdf",
            DeclaredContentType: "application/pdf",
            DeclaredSize: 1024,
            OwnerId: "user-1",
            Status: PendingUploadStatus.Pending,
            CreatedAt: _baseNow,
            ExpiresAt: _baseNow.AddMinutes(10),
            ConfirmedAt: null,
            CustomMetadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source"] = "contract-test",
            });

        await store.CreateAsync(created, ct);

        PendingUploadRecord? fetched = await store.GetAsync(uploadId, ct);
        Assert.NotNull(fetched);
        Assert.Equal(created.ObjectKey, fetched.ObjectKey);
        Assert.Equal(created.SafeFileName, fetched.SafeFileName);
        Assert.Equal(created.DeclaredContentType, fetched.DeclaredContentType);
        Assert.Equal(created.DeclaredSize, fetched.DeclaredSize);
        Assert.Equal(created.OwnerId, fetched.OwnerId);
        Assert.Equal(PendingUploadStatus.Pending, fetched.Status);
        Assert.Equal("contract-test", fetched.CustomMetadata["source"]);
        Assert.Null(fetched.ConfirmedAt);

        Assert.Null(await store.GetAsync(Guid.CreateVersion7(), ct));

        // Atomic confirm succeeds once and rejects subsequent confirm or reject.
        Assert.True(await store.TryConfirmAsync(uploadId, ct));
        Assert.False(await store.TryConfirmAsync(uploadId, ct));
        Assert.False(await store.TryRejectAsync(uploadId, ct));

        PendingUploadRecord? confirmed = await store.GetAsync(uploadId, ct);
        Assert.NotNull(confirmed);
        Assert.Equal(PendingUploadStatus.Confirmed, confirmed.Status);
        Assert.NotNull(confirmed.ConfirmedAt);

        // Reject transitions pending upload cleanly and blocks later confirm.
        Guid rejectedId = Guid.CreateVersion7();
        await store.CreateAsync(
            created with
            {
                UploadId = rejectedId,
                ObjectKey = $"uploads/{rejectedId:N}/bad.txt",
                SafeFileName = "bad.txt",
                DeclaredContentType = "text/plain",
                CustomMetadata = StorageObjectMetadata.EmptyMetadata,
            },
            ct);

        Assert.True(await store.TryRejectAsync(rejectedId, ct));
        Assert.False(await store.TryRejectAsync(rejectedId, ct));
        Assert.False(await store.TryConfirmAsync(rejectedId, ct));

        PendingUploadRecord? rejected = await store.GetAsync(rejectedId, ct);
        Assert.NotNull(rejected);
        Assert.Equal(PendingUploadStatus.Rejected, rejected.Status);

        // Expired pending upload cannot be confirmed and is claimed exactly once by cleanup.
        Guid expiringSoonId = Guid.CreateVersion7();
        await store.CreateAsync(
            created with
            {
                UploadId = expiringSoonId,
                ObjectKey = $"uploads/{expiringSoonId:N}/orphan.png",
                SafeFileName = "orphan.png",
                DeclaredContentType = "image/png",
                ExpiresAt = _baseNow.AddMinutes(5),
                CustomMetadata = StorageObjectMetadata.EmptyMetadata,
            },
            ct);

        Guid longLivedId = Guid.CreateVersion7();
        await store.CreateAsync(
            created with
            {
                UploadId = longLivedId,
                ObjectKey = $"uploads/{longLivedId:N}/active.png",
                SafeFileName = "active.png",
                DeclaredContentType = "image/png",
                ExpiresAt = _baseNow.AddMinutes(30),
                CustomMetadata = StorageObjectMetadata.EmptyMetadata,
            },
            ct);

        timeProvider.Advance(TimeSpan.FromMinutes(6));

        Assert.False(await store.TryConfirmAsync(expiringSoonId, ct));

        Task<IReadOnlyList<PendingUploadRecord>> firstClaimTask = store.ClaimExpiredAsync(10, ct);
        Task<IReadOnlyList<PendingUploadRecord>> secondClaimTask = store.ClaimExpiredAsync(10, ct);
        IReadOnlyList<PendingUploadRecord>[] results = await Task.WhenAll(firstClaimTask, secondClaimTask);

        List<PendingUploadRecord> combined = [.. results[0], .. results[1]];
        PendingUploadRecord claimed = Assert.Single(combined);
        Assert.Equal(expiringSoonId, claimed.UploadId);
        Assert.Equal(PendingUploadStatus.Expired, claimed.Status);

        PendingUploadRecord? stillActive = await store.GetAsync(longLivedId, ct);
        Assert.NotNull(stillActive);
        Assert.Equal(PendingUploadStatus.Pending, stillActive.Status);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
