using System.Net;
using System.Net.Http.Json;
using Kern.Core.Audit;
using Kern.Data.Audit;
using Kern.Data.Testing;
using Kern.Playground.Data;
using Kern.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class AuditInterceptorAndPlaygroundTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    [Fact]
    public async Task Playground_PostApiTasks_RecordsTaskCreatedAuditEvent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernTestApp<global::Program> app = await KernTestApp<global::Program>.CreateAsync(cancellationToken: ct);
        using HttpClient client = app.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/tasks",
            new { title = "Audit integration test task", notes = "Verify audit recording" },
            ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        IKernAuditLog auditLog = app.Services.GetRequiredService<IKernAuditLog>();
        IReadOnlyList<AuditEvent> events = await auditLog.QueryAsync(
            new AuditQuery { Action = "task.created", Limit = 10 },
            ct);

        AuditEvent recorded = Assert.Single(events);
        Assert.Equal("task", recorded.ResourceType);
        Assert.NotNull(recorded.ResourceIdHash);
        Assert.Equal(64, recorded.ResourceIdHash.Length);
        Assert.Equal(AuditOutcome.Success, recorded.Outcome);
    }

    [Fact]
    public async Task SaveChangesInterceptor_RecordsOnlyAuditableEntitiesAndAllowlistedProperties()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string? adminConnection = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        if (string.IsNullOrWhiteSpace(adminConnection))
        {
            adminConnection = _defaultPostgresConnectionString;
        }

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            adminConnection,
            cancellationToken: ct);
        {
            FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
            InMemoryAuditStore store = new(time);
            KernAuditLog auditLog = new(store, new KernAuditOptions(), time);
            TestActorAccessor actorAccessor = new(AuditActorType.User, "interceptor-user-7");
            KernAuditSaveChangesInterceptor interceptor = new(auditLog, actorAccessor);

            DbContextOptions<PlaygroundDbContext> dbOptions = new DbContextOptionsBuilder<PlaygroundDbContext>()
                .UseNpgsql(database.ConnectionString)
                .AddInterceptors(interceptor)
                .Options;

            await using PlaygroundDbContext db = new(dbOptions);
            await db.Database.MigrateAsync(ct);

            TaskEntity entity = new()
            {
                Title = "Sensitive title not annotated",
                Notes = "Private notes not annotated",
                Done = false,
                OwnerId = "owner-secret-id",
                CreatedAt = time.GetUtcNow(),
            };
            db.Tasks.Add(entity);
            await db.SaveChangesAsync(ct);

            // Modifying only unannotated Notes should NOT emit an update event.
            entity.Notes = "Updated private notes";
            await db.SaveChangesAsync(ct);

            // Modifying allowlisted Done SHOULD emit task.updated with only 'done' + 'changed_fields'.
            entity.Done = true;
            await db.SaveChangesAsync(ct);

            IReadOnlyList<AuditEvent> events = await auditLog.QueryAsync(new AuditQuery { Limit = 10 }, ct);
            Assert.Equal(2, events.Count);

            AuditEvent updated = events[0];
            Assert.Equal("task.updated", updated.Action);
            Assert.Equal("true", updated.Metadata["done"]);
            Assert.Equal("done", updated.Metadata["changed_fields"]);
            Assert.DoesNotContain("notes", updated.Metadata.Keys);
            Assert.DoesNotContain("title", updated.Metadata.Keys);
            Assert.DoesNotContain("ownerid", updated.Metadata.Keys);
            Assert.Equal(KernAuditRedactor.HashIdentifier("interceptor-user-7"), updated.ActorIdHash);

            AuditEvent created = events[1];
            Assert.Equal("task.created", created.Action);
            Assert.Equal("false", created.Metadata["done"]);
        }
    }

    private sealed class TestActorAccessor(AuditActorType actorType, string? actorId) : IAuditActorContextAccessor
    {
        public (AuditActorType ActorType, string? ActorId) GetCurrentActor() => (actorType, actorId);
    }
}
