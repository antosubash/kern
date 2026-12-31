using System.Net;
using System.Text.Json;
using Kern.Core;
using Kern.Core.UI;
using Kern.Data.Conventions;
using Kern.Data.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class EntityConventionsTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TimestampsSoftDeleteForceRemoveAndRestore_WorkEndToEndOnPostgres()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        FakeTimeProvider clock = new(_fixedNow);
        KernEntityConventionsInterceptor interceptor = new(clock);

        await using (ConventionsTestDbContext db = CreateDbContext(database.ConnectionString, interceptor))
        {
            await db.Database.EnsureCreatedAsync(ct);

            TrackedNote note = new() { Title = "Initial note" };
            db.Notes.Add(note);
            await db.SaveChangesAsync(ct);

            Assert.Equal(_fixedNow, note.CreatedAt);
            Assert.Equal(_fixedNow, note.UpdatedAt);
            Assert.Null(note.DeletedAt);
            Assert.NotEqual(0u, note.RowVersion);

            // Update advances UpdatedAt while protecting CreatedAt from accidental overwrite.
            clock.Advance(TimeSpan.FromMinutes(10));
            note.Title = "Updated note";
            note.CreatedAt = _fixedNow.AddYears(-5);
            await db.SaveChangesAsync(ct);

            await db.Entry(note).ReloadAsync(ct);
            Assert.Equal(_fixedNow, note.CreatedAt);
            Assert.Equal(_fixedNow.AddMinutes(10), note.UpdatedAt);

            // Soft delete converts Remove() into DeletedAt update and hides from default queries.
            clock.Advance(TimeSpan.FromMinutes(5));
            db.Notes.Remove(note);
            await db.SaveChangesAsync(ct);

            Assert.Empty(await db.Notes.ToListAsync(ct));
            TrackedNote? includingDeleted = await db.Notes.IgnoreQueryFilters().SingleOrDefaultAsync(ct);
            Assert.NotNull(includingDeleted);
            Assert.Equal(_fixedNow.AddMinutes(15), includingDeleted.DeletedAt);

            // Restore clears DeletedAt and makes it visible again.
            clock.Advance(TimeSpan.FromMinutes(5));
            db.Restore(includingDeleted);
            await db.SaveChangesAsync(ct);

            TrackedNote restored = await db.Notes.SingleAsync(ct);
            Assert.Null(restored.DeletedAt);
            Assert.Equal(_fixedNow.AddMinutes(20), restored.UpdatedAt);

            // ForceRemove permanently deletes the row from PostgreSQL.
            db.ForceRemove(restored);
            await db.SaveChangesAsync(ct);
            Assert.Empty(await db.Notes.IgnoreQueryFilters().ToListAsync(ct));
        }
    }

    [Fact]
    public async Task XminOptimisticConcurrency_ThrowsDbUpdateConcurrencyExceptionOnStaleUpdate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        FakeTimeProvider clock = new(_fixedNow);
        KernEntityConventionsInterceptor interceptor = new(clock);

        int noteId;
        await using (ConventionsTestDbContext seed = CreateDbContext(database.ConnectionString, interceptor))
        {
            await seed.Database.EnsureCreatedAsync(ct);
            TrackedNote note = new() { Title = "Concurrent note" };
            seed.Notes.Add(note);
            await seed.SaveChangesAsync(ct);
            noteId = note.Id;
        }

        // Load the same row into two independent contexts (simulating two web nodes).
        await using ConventionsTestDbContext ctxA = CreateDbContext(database.ConnectionString, interceptor);
        await using ConventionsTestDbContext ctxB = CreateDbContext(database.ConnectionString, interceptor);

        TrackedNote noteA = await ctxA.Notes.SingleAsync(n => n.Id == noteId, ct);
        TrackedNote noteB = await ctxB.Notes.SingleAsync(n => n.Id == noteId, ct);

        noteA.Title = "Node A wins";
        await ctxA.SaveChangesAsync(ct);

        noteB.Title = "Node B stale write";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ctxB.SaveChangesAsync(ct));
    }

    [Fact]
    public async Task HandleConcurrencyConflictsFilter_TranslatesExceptionToRedacted409Problem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Routes.Api = static api =>
        {
            api.MapPatch(
                    "/items/{id:int}",
                    static (int id) =>
                    {
                        throw new DbUpdateConcurrencyException($"Sensitive SQL detail for secret-row-{id}");
                    })
                .HandleConcurrencyConflicts("item");
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        using HttpRequestMessage req = new(HttpMethod.Patch, new Uri("/api/items/42", UriKind.Relative));
        HttpResponseMessage resp = await client.SendAsync(req, ct);

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
        string body = await resp.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("Sensitive SQL detail", body, StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(body);
        Assert.Equal(KernUiConventions.ConflictErrorType, doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(KernUiConventions.ConflictErrorCode, doc.RootElement.GetProperty("code").GetString());
        Assert.Equal("item", doc.RootElement.GetProperty("resource").GetString());
        Assert.True(doc.RootElement.GetProperty("retryable").GetBoolean());
    }

    private static ConventionsTestDbContext CreateDbContext(
        string connectionString,
        KernEntityConventionsInterceptor interceptor)
    {
        DbContextOptions<ConventionsTestDbContext> options = new DbContextOptionsBuilder<ConventionsTestDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(interceptor)
            .Options;
        return new ConventionsTestDbContext(options);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class ConventionsTestDbContext(DbContextOptions<ConventionsTestDbContext> options) : DbContext(options)
    {
        public DbSet<TrackedNote> Notes => Set<TrackedNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<TrackedNote>(static entity =>
            {
                entity.ToTable("tracked_notes");
                entity.HasKey(static n => n.Id);
                entity.Property(static n => n.Title).IsRequired().HasMaxLength(200);
            });

            modelBuilder.ApplyKernConventions();
        }
    }

    private sealed class TrackedNote : ITimestampedEntity, ISoftDeletable, IConcurrencyEntity
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public uint RowVersion { get; set; }
    }
}
