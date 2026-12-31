using Kern.Core.Notifications;
using Kern.Core.Pagination;
using Kern.Data.Notifications;
using Kern.Data.Testing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class NotificationStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _baseTime = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryStore_SatisfiesNotificationContract()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_baseTime);
        InMemoryNotificationStore store = new(timeProvider);
        await RunContractAsync(store, timeProvider, ct);
    }

    [Fact]
    public async Task PostgresStore_SatisfiesNotificationContract()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);
        FakeTimeProvider timeProvider = new(_baseTime);
        await using PostgresNotificationStore store = new(database.ConnectionString, timeProvider, useClientClock: true);
        await RunContractAsync(store, timeProvider, ct);
    }

    [Fact]
    public void BadInputs_AreRejectedByNotificationValidation()
    {
        KernNotificationOptions options = new();
        FakeTimeProvider timeProvider = new(_baseTime);

        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeRecipient(new NotificationRecipient("   "), options));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeRecipient(new NotificationRecipient(new string('u', 201)), options));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeRecipient(new NotificationRecipient("user\n1"), options));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeRecipient(new NotificationRecipient("user-1", "not-an-email"), options));

        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeEnvelope(
                new NotificationEnvelope(Guid.CreateVersion7(), new NotificationRecipient("user-1"), "", "Title", "Body"),
                options,
                timeProvider));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeEnvelope(
                new NotificationEnvelope(Guid.CreateVersion7(), new NotificationRecipient("user-1"), "bad type!", "Title", "Body"),
                options,
                timeProvider));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeEnvelope(
                new NotificationEnvelope(Guid.CreateVersion7(), new NotificationRecipient("user-1"), "task.assigned", "  ", "Body"),
                options,
                timeProvider));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeEnvelope(
                new NotificationEnvelope(Guid.CreateVersion7(), new NotificationRecipient("user-1"), "task.assigned", new string('T', 201), "Body"),
                options,
                timeProvider));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeEnvelope(
                new NotificationEnvelope(Guid.CreateVersion7(), new NotificationRecipient("user-1"), "task.assigned", "Title", new string('B', 4001)),
                options,
                timeProvider));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeEnvelope(
                new NotificationEnvelope(Guid.CreateVersion7(), new NotificationRecipient("user-1"), "task.assigned", "Title", "Body", "javascript:alert(1)"),
                options,
                timeProvider));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeEnvelope(
                new NotificationEnvelope(Guid.CreateVersion7(), new NotificationRecipient("user-1"), "task.assigned", "Title", "Body", "//evil.example/steal"),
                options,
                timeProvider));
        Assert.Throws<ArgumentException>(() =>
            KernNotificationValidation.ValidateAndNormalizeEnvelope(
                new NotificationEnvelope(
                    Guid.CreateVersion7(),
                    new NotificationRecipient("user-1"),
                    "task.assigned",
                    "Title",
                    "Body",
                    "/tasks",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["blob"] = new string('x', 9000) }),
                options,
                timeProvider));

        Assert.Throws<ArgumentException>(() => KernNotificationValidation.NormalizeChannelName("Invalid Channel"));
        Assert.Throws<ArgumentException>(() => KernNotificationValidation.ValidateAndResolveChannels([], options));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernNotificationValidation.ValidatePagination(0, 10, options));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernNotificationValidation.ValidatePagination(1, 0, options));
        Assert.Throws<ArgumentOutOfRangeException>(() => KernNotificationValidation.ValidatePagination(1, 101, options));
    }

    private static async Task RunContractAsync(
        INotificationStore store,
        FakeTimeProvider timeProvider,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        DataProtectionCursorCodec cursorCodec = new(new EphemeralDataProtectionProvider());

        const string userA = "user-a";
        const string userB = "user-b";

        Guid id1 = Guid.Parse("01940000-0000-7000-8000-000000000001");
        Guid id2 = Guid.Parse("01940000-0000-7000-8000-000000000002");
        Guid id3 = Guid.Parse("01940000-0000-7000-8000-000000000003");
        Guid id4 = Guid.Parse("01940000-0000-7000-8000-000000000004");
        Guid id5 = Guid.Parse("01940000-0000-7000-8000-000000000005");
        Guid otherId = Guid.Parse("01940000-0000-7000-8000-000000000099");

        NotificationRecord first = CreateRecord(id1, userA, "First", _baseTime);
        Assert.True(await store.CreateAsync(first, ct));
        Assert.False(await store.CreateAsync(first, ct));

        // Intentionally share timestamp between id2 and id3 to verify deterministic tie-breaking on ID.
        Assert.True(await store.CreateAsync(CreateRecord(id2, userA, "Second", _baseTime.AddMinutes(1)), ct));
        Assert.True(await store.CreateAsync(CreateRecord(id3, userA, "Third", _baseTime.AddMinutes(1)), ct));
        Assert.True(await store.CreateAsync(CreateRecord(id4, userA, "Fourth", _baseTime.AddMinutes(2)), ct));
        Assert.True(await store.CreateAsync(CreateRecord(id5, userA, "Fifth", _baseTime.AddMinutes(3)), ct));
        Assert.True(await store.CreateAsync(CreateRecord(otherId, userB, "Other", _baseTime.AddMinutes(4)), ct));

        // Ownership isolation.
        Assert.Null(await store.GetByIdAsync(id1, userB, ct));
        Assert.NotNull(await store.GetByIdAsync(id1, userA, ct));
        Assert.False(await store.MarkAsReadAsync(id1, userB, ct));
        Assert.Equal(5, await store.GetUnreadCountAsync(userA, ct));
        Assert.Equal(1, await store.GetUnreadCountAsync(userB, ct));

        // Mark single notification read idempotently.
        timeProvider.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await store.MarkAsReadAsync(id5, userA, ct));
        Assert.False(await store.MarkAsReadAsync(id5, userA, ct));
        NotificationRecord? readRecord = await store.GetByIdAsync(id5, userA, ct);
        Assert.NotNull(readRecord);
        Assert.True(readRecord.IsRead);
        Assert.Equal(4, await store.GetUnreadCountAsync(userA, ct));

        // Recent ordering + unread filtering.
        IReadOnlyList<NotificationRecord> recentUnread = await store.ListRecentAsync(userA, 2, unreadOnly: true, ct);
        Assert.Equal([id4, id3], recentUnread.Select(static r => r.Id).ToArray());

        // Offset pagination.
        Paginated<NotificationRecord> page1 = await store.GetPageAsync(userA, page: 1, perPage: 2, unreadOnly: false, ct);
        Assert.Equal(5, page1.Total);
        Assert.Equal(3, page1.TotalPages);
        Assert.True(page1.HasNext);
        Assert.False(page1.HasPrevious);
        Assert.Equal([id5, id4], page1.Items.Select(static r => r.Id).ToArray());

        Paginated<NotificationRecord> page2 = await store.GetPageAsync(userA, page: 2, perPage: 2, unreadOnly: false, ct);
        Assert.Equal([id3, id2], page2.Items.Select(static r => r.Id).ToArray());

        Paginated<NotificationRecord> beyond = await store.GetPageAsync(userA, page: 10, perPage: 2, unreadOnly: false, ct);
        Assert.Empty(beyond.Items);
        Assert.Equal(5, beyond.Total);

        // Cursor pagination forward and backward with deterministic tie-breaking.
        CursorPage<NotificationRecord> c1 = await store.GetCursorPageAsync(
            userA,
            new CursorQuery(Cursor: null, PerPage: 2, Sort: null, SortDirection.Descending),
            cursorCodec,
            unreadOnly: false,
            ct);
        Assert.True(c1.HasMore);
        Assert.NotNull(c1.NextCursor);
        Assert.Null(c1.PrevCursor);
        Assert.Equal([id5, id4], c1.Items.Select(static r => r.Id).ToArray());

        CursorPage<NotificationRecord> c2 = await store.GetCursorPageAsync(
            userA,
            new CursorQuery(c1.NextCursor, PerPage: 2, Sort: null, SortDirection.Descending),
            cursorCodec,
            unreadOnly: false,
            ct);
        Assert.True(c2.HasMore);
        Assert.NotNull(c2.NextCursor);
        Assert.NotNull(c2.PrevCursor);
        Assert.Equal([id3, id2], c2.Items.Select(static r => r.Id).ToArray());

        CursorPage<NotificationRecord> cBack = await store.GetCursorPageAsync(
            userA,
            new CursorQuery(c2.PrevCursor, PerPage: 2, Sort: null, SortDirection.Descending),
            cursorCodec,
            unreadOnly: false,
            ct);
        Assert.Equal([id5, id4], cBack.Items.Select(static r => r.Id).ToArray());

        await Assert.ThrowsAsync<FormatException>(() =>
            store.GetCursorPageAsync(
                userA,
                new CursorQuery("tampered_cursor_value", PerPage: 2, Sort: null, SortDirection.Descending),
                cursorCodec,
                unreadOnly: false,
                ct));

        // Mark all read affects only target user.
        int marked = await store.MarkAllAsReadAsync(userA, ct);
        Assert.Equal(4, marked);
        Assert.Equal(0, await store.GetUnreadCountAsync(userA, ct));
        Assert.Equal(1, await store.GetUnreadCountAsync(userB, ct));

        // Preferences default enabled and isolate per user.
        Assert.True(await store.IsChannelEnabledAsync(userA, KernNotificationDefaults.MailChannel, ct));
        _ = await store.SetPreferenceAsync(userA, KernNotificationDefaults.MailChannel, enabled: false, ct);
        Assert.False(await store.IsChannelEnabledAsync(userA, KernNotificationDefaults.MailChannel, ct));
        Assert.True(await store.IsChannelEnabledAsync(userB, KernNotificationDefaults.MailChannel, ct));

        IReadOnlyList<NotificationPreference> prefs = await store.GetPreferencesAsync(userA, ct);
        NotificationPreference pref = Assert.Single(prefs);
        Assert.Equal(KernNotificationDefaults.MailChannel, pref.Channel);
        Assert.False(pref.Enabled);
    }

    private static NotificationRecord CreateRecord(Guid id, string recipientId, string title, DateTimeOffset createdAt) =>
        new(
            id,
            recipientId,
            "task.assigned",
            title,
            $"Body for {title}",
            "/tasks",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["key"] = "value" },
            readAt: null,
            createdAt);

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
