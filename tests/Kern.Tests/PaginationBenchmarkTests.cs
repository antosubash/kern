using Kern.Core.Pagination;
using Kern.Data.Pagination;
using Kern.Data.Testing;
using Kern.Playground.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class PaginationBenchmarkTests
{
    private const int _seedCount = 5000;
    private const int _perPage = 25;

    [Fact]
    public async Task PostgresPagination_BenchmarkOffsetVsCursorAtShallowAndDeepPositions()
    {
        string? adminConnectionString = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (adminConnectionString is null)
        {
            HotPathBenchmarkMetrics.WriteSkip(nameof(PostgresPagination_BenchmarkOffsetVsCursorAtShallowAndDeepPositions), HotPathBenchmarkMetrics.PostgresUrlEnvVar);
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();
        iterations = Math.Min(iterations, 150);
        warmup = Math.Min(warmup, 25);

        await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(adminConnectionString, ct);
        await using PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString);
        await dbContext.Database.MigrateAsync(ct);

        DateTimeOffset baseTime = HotPathBenchmarkMetrics.FixedNow;
        List<TaskEntity> entities = new(_seedCount);
        for (int i = 1; i <= _seedCount; i++)
        {
            entities.Add(new TaskEntity
            {
                Title = $"Benchmark task {i}",
                Notes = "Pagination benchmark payload",
                Done = i % 3 == 0,
                CreatedAt = baseTime.AddSeconds(i),
            });
        }

        dbContext.Tasks.AddRange(entities);
        await dbContext.SaveChangesAsync(ct);
        dbContext.ChangeTracker.Clear();

        ServiceCollection services = new();
        services.AddKernPagination();
        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        IKernCursorCodec codec = serviceProvider.GetRequiredService<IKernCursorCodec>();

        int deepRowId = entities[4500].Id;
        int deepPageNumber = 181; // (181 - 1) * 25 = 4500
        string deepCursor = codec.Encode(
            new CursorPayload(
                DataProtectionCursorCodec.CurrentVersion,
                "id",
                SortDirection.Ascending,
                IsBackward: false,
                deepRowId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                deepRowId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            "bench.tasks.v1");

        IQueryable<TaskEntity> orderedQuery = dbContext.Tasks.AsNoTracking().OrderBy(static t => t.Id);
        IQueryable<TaskEntity> baseQuery = dbContext.Tasks.AsNoTracking();

        var shallowOffset = await HotPathBenchmarkMetrics.MeasureAsync(
            "offset.page1",
            warmup,
            iterations,
            async _ =>
            {
                Paginated<TaskEntity> page = await orderedQuery.PaginateAsync(1, _perPage, ct);
                Assert.Equal(_perPage, page.Items.Count);
            });

        var shallowCursor = await HotPathBenchmarkMetrics.MeasureAsync(
            "cursor.page1",
            warmup,
            iterations,
            async _ =>
            {
                CursorPage<TaskEntity> page = await baseQuery.CursorPaginateAsync(
                    new CursorQuery(null, _perPage, "id", SortDirection.Ascending),
                    "id",
                    static t => t.Id,
                    static t => t.Id,
                    codec,
                    "bench.tasks.v1",
                    ct);
                Assert.Equal(_perPage, page.Items.Count);
            });

        var deepOffset = await HotPathBenchmarkMetrics.MeasureAsync(
            "offset.page181",
            warmup,
            iterations,
            async _ =>
            {
                Paginated<TaskEntity> page = await orderedQuery.PaginateAsync(deepPageNumber, _perPage, ct);
                Assert.Equal(_perPage, page.Items.Count);
            });

        var deepCursorResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "cursor.after4500",
            warmup,
            iterations,
            async _ =>
            {
                CursorPage<TaskEntity> page = await baseQuery.CursorPaginateAsync(
                    new CursorQuery(deepCursor, _perPage, "id", SortDirection.Ascending),
                    "id",
                    static t => t.Id,
                    static t => t.Id,
                    codec,
                    "bench.tasks.v1",
                    ct);
                Assert.Equal(_perPage, page.Items.Count);
            });

        HotPathBenchmarkMetrics.WriteResult(shallowOffset);
        HotPathBenchmarkMetrics.WriteResult(shallowCursor);
        HotPathBenchmarkMetrics.WriteResult(deepOffset);
        HotPathBenchmarkMetrics.WriteResult(deepCursorResult);
    }

    private static PlaygroundDbContext CreateDbContext(string connectionString)
    {
        DbContextOptions<PlaygroundDbContext> options = new DbContextOptionsBuilder<PlaygroundDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new PlaygroundDbContext(options);
    }
}
