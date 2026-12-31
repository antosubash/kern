using System.Globalization;
using Kern.Data.Testing;
using Kern.Playground.Data;
using Kern.Testing.Factories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class TestFactoryTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Make_UsesDeterministicPerInstanceSequencesWithZeroCrossInstanceLeakage()
    {
        FakeTimeProvider clockA = new(_fixedNow);
        FakeTimeProvider clockB = new(_fixedNow.AddHours(2));

        WidgetFactory factoryA = new(clockA);
        WidgetFactory factoryB = new(clockB);

        Widget a1 = factoryA.Make();
        Widget a2 = factoryA.Make();
        Widget b1 = factoryB.Make();

        Assert.Equal("Widget 1", a1.Name);
        Assert.Equal("Widget 2", a2.Name);
        Assert.Equal("Widget 1", b1.Name);
        Assert.Equal(_fixedNow, a1.CreatedAt);
        Assert.Equal(_fixedNow.AddHours(2), b1.CreatedAt);
    }

    [Fact]
    public void StateWithAndSequence_AreImmutableAndDoNotMutateParentFactory()
    {
        WidgetFactory baseFactory = new(new FakeTimeProvider(_fixedNow));

        KernFactory<Widget> taggedFactory = baseFactory.State(static w => w with { Tag = "vip" });
        KernFactory<Widget> indexedFactory = taggedFactory.State(static (w, seq) => w with
        {
            Name = string.Create(CultureInfo.InvariantCulture, $"{w.Name}#{seq}")
        });

        Func<Widget, Widget>[] sequenceStates =
        [
            static w => w with { Priority = 1 },
            static w => w with { Priority = 2 }
        ];
        KernFactory<Widget> cyclingFactory = baseFactory.Sequence(sequenceStates);

        // Mutating the caller's array after Sequence(...) must not affect the factory.
        sequenceStates[0] = static w => w with { Priority = 999 };

        // Parent factory remains completely unaffected by derived factories.
        Widget baseItem = baseFactory.Make();
        Assert.Equal("Widget 1", baseItem.Name);
        Assert.Equal("default", baseItem.Tag);
        Assert.Equal(0, baseItem.Priority);

        Widget derivedItem = indexedFactory.Make();
        Assert.Equal("Widget 1#1", derivedItem.Name);
        Assert.Equal("vip", derivedItem.Tag);

        IReadOnlyList<Widget> cycled = cyclingFactory.MakeMany(5);
        Assert.Equal(5, cycled.Count);
        Assert.Equal(1, cycled[0].Priority);
        Assert.Equal(2, cycled[1].Priority);
        Assert.Equal(1, cycled[2].Priority);
        Assert.Equal(2, cycled[3].Priority);
        Assert.Equal(1, cycled[4].Priority);
    }

    [Fact]
    public void WithAndAfterMaking_ExecuteInOrderAndValidateInputs()
    {
        List<string> events = [];

        TaskEntityFactory baseFactory = new(new FakeTimeProvider(_fixedNow));
        KernFactory<TaskEntity> configured = baseFactory
            .With(static task => task.Notes = "configured")
            .AfterMaking(task =>
            {
                events.Add($"after1:{task.Title}:{task.Notes}");
                task.Notes += ":hook1";
            })
            .AfterMaking(task => events.Add($"after2:{task.Notes}"));

        IReadOnlyList<TaskEntity> zero = configured.MakeMany(0);
        Assert.Empty(zero);
        Assert.Empty(events);

        TaskEntity item = configured.Make();
        Assert.Equal("Task 1", item.Title);
        Assert.Equal("configured:hook1", item.Notes);
        Assert.Equal(2, events.Count);
        Assert.Equal("after1:Task 1:configured", events[0]);
        Assert.Equal("after2:configured:hook1", events[1]);

        // Parent factory does not invoke child AfterMaking hooks or With mutators.
        TaskEntity fromParent = baseFactory.Make();
        Assert.Equal("Task 1", fromParent.Title);
        Assert.Equal(string.Empty, fromParent.Notes);
        Assert.Equal(2, events.Count);

        Assert.Throws<ArgumentOutOfRangeException>(() => configured.MakeMany(-1));
        Assert.Throws<ArgumentException>(() => baseFactory.Sequence());
        Assert.Throws<ArgumentNullException>(() => baseFactory.Sequence((Func<TaskEntity, TaskEntity>)null!));
        Assert.Throws<ArgumentNullException>(() => baseFactory.State((Func<TaskEntity, TaskEntity>)null!));
        Assert.Throws<ArgumentNullException>(() => baseFactory.With(null!));
        Assert.Throws<ArgumentNullException>(() => baseFactory.AfterMaking(null!));
    }

    [Fact]
    public async Task KernDbFactory_PersistsSingleAndBatchEntitiesToPostgresAndRunsAfterCreating()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            MigrateAsync,
            ct);

        FakeTimeProvider clock = new(_fixedNow);
        List<int> afterCreatedIds = [];

        TaskEntityFactory baseFactory = new(clock);
        KernDbFactory<TaskEntity, PlaygroundDbContext> trackedFactory = baseFactory
            .With(static task => task.OwnerId = "user-42")
            .AfterCreating(async (task, db, token) =>
            {
                afterCreatedIds.Add(task.Id);
                task.Notes = string.Create(CultureInfo.InvariantCulture, $"persisted:{task.Id}");
                await db.SaveChangesAsync(token);
            });

        await using (PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString))
        {
            TaskEntity created = await trackedFactory.CreateAsync(dbContext, ct);
            Assert.True(created.Id > 0);
            Assert.Equal("Task 1", created.Title);
            Assert.Equal("user-42", created.OwnerId);
            Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"persisted:{created.Id}"), created.Notes);
            Assert.Single(afterCreatedIds, created.Id);

            // Batch creation with Sequence cycling and AfterCreating hooks.
            KernDbFactory<TaskEntity, PlaygroundDbContext> batchFactory = trackedFactory.Sequence(
                static task =>
                {
                    task.Done = false;
                    return task;
                },
                static task =>
                {
                    task.Done = true;
                    return task;
                });

            IReadOnlyList<TaskEntity> emptyBatch = await batchFactory.CreateManyAsync(dbContext, 0, ct);
            Assert.Empty(emptyBatch);

            IReadOnlyList<TaskEntity> batch = await batchFactory.CreateManyAsync(dbContext, 3, ct);
            Assert.Equal(3, batch.Count);
            Assert.False(batch[0].Done);
            Assert.True(batch[1].Done);
            Assert.False(batch[2].Done);
            Assert.All(batch, static t => Assert.True(t.Id > 0));
            Assert.Equal(4, afterCreatedIds.Count);

            // Parent factory must not run derived AfterCreating callbacks.
            TaskEntity parentCreated = await baseFactory.CreateAsync(dbContext, ct);
            Assert.True(parentCreated.Id > 0);
            Assert.Null(parentCreated.OwnerId);
            Assert.Equal(string.Empty, parentCreated.Notes);
            Assert.Equal(4, afterCreatedIds.Count);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => baseFactory.CreateManyAsync(dbContext, -1, ct));
        }

        // Verify persisted state in PostgreSQL using a fresh DbContext.
        await using (PlaygroundDbContext verifyContext = CreateDbContext(database.ConnectionString))
        {
            List<TaskEntity> persisted = await verifyContext.Tasks
                .OrderBy(static t => t.Id)
                .ToListAsync(ct);

            Assert.Equal(5, persisted.Count);
            Assert.Equal(4, persisted.Count(static t => t.OwnerId == "user-42"));
            Assert.Equal(1, persisted.Count(static t => t.Done));
            Assert.All(
                persisted.Where(static t => t.OwnerId == "user-42"),
                static t => Assert.StartsWith("persisted:", t.Notes, StringComparison.Ordinal));
        }
    }

    private static async Task MigrateAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using PlaygroundDbContext dbContext = CreateDbContext(connectionString);
        await dbContext.Database.MigrateAsync(cancellationToken);
    }

    private static PlaygroundDbContext CreateDbContext(string connectionString)
    {
        DbContextOptions<PlaygroundDbContext> options = new DbContextOptionsBuilder<PlaygroundDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new PlaygroundDbContext(options);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed record Widget(string Name, string Tag, int Priority, DateTimeOffset CreatedAt);

    private sealed class WidgetFactory : KernFactory<Widget>
    {
        public WidgetFactory(TimeProvider? timeProvider = null)
            : base(timeProvider)
        {
        }

        protected override Widget Definition(int sequence)
        {
            return new Widget(
                string.Create(CultureInfo.InvariantCulture, $"Widget {sequence}"),
                "default",
                0,
                TimeProvider.GetUtcNow());
        }
    }

    private sealed class TaskEntityFactory : KernDbFactory<TaskEntity, PlaygroundDbContext>
    {
        public TaskEntityFactory(TimeProvider? timeProvider = null)
            : base(timeProvider)
        {
        }

        protected override TaskEntity Definition(int sequence)
        {
            return new TaskEntity
            {
                Title = string.Create(CultureInfo.InvariantCulture, $"Task {sequence}"),
                Notes = string.Empty,
                Done = false,
                CreatedAt = TimeProvider.GetUtcNow(),
            };
        }
    }
}
