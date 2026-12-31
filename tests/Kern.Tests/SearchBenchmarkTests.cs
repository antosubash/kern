using Kern.Core.Pagination;
using Kern.Core.Search;
using Kern.Data.Search;
using Kern.Data.Testing;
using Kern.Playground.Data;
using Kern.Playground.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kern.Tests;

public sealed class SearchBenchmarkTests
{
    private const int _seedCount = 5000;
    private const int _perPage = 25;

    [Fact]
    public async Task PostgresFullTextSearch_BenchmarkGinIndexedRankedSearchOver5000Rows()
    {
        string? adminConnectionString = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (adminConnectionString is null)
        {
            HotPathBenchmarkMetrics.WriteSkip(nameof(PostgresFullTextSearch_BenchmarkGinIndexedRankedSearchOver5000Rows), HotPathBenchmarkMetrics.PostgresUrlEnvVar);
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
            string topic = (i % 50) switch
            {
                0 => "postgres indexing vector",
                1 => "inertia reactive props",
                2 => "blazor server rendering",
                _ => "general monolith workflow",
            };

            entities.Add(new TaskEntity
            {
                Title = $"Benchmark task {i} ({topic})",
                Notes = i % 10 == 0
                    ? $"Detailed notes about {topic} and full-text search ranking performance."
                    : "Routine operational task item.",
                Done = i % 3 == 0,
                CreatedAt = baseTime.AddSeconds(i),
            });
        }

        dbContext.Tasks.AddRange(entities);
        await dbContext.SaveChangesAsync(ct);
        dbContext.ChangeTracker.Clear();

        // Update planner statistics so PostgreSQL chooses the GIN index plan accurately.
        await using (NpgsqlConnection connection = new(database.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using NpgsqlCommand analyze = new("ANALYZE \"Tasks\"", connection);
            await analyze.ExecuteNonQueryAsync(ct);
        }

        IQueryable<TaskEntity> baseQuery = dbContext.Tasks.AsNoTracking();
        PageQuery pageQuery = new(1, _perPage, SearchDefaults.SortRank, SortDirection.Descending);
        SearchQuery selectiveQuery = new("postgres indexing");
        SearchQuery coverDensityQuery = new("postgres indexing vector");

        var rankedResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "fts.gin.rank.page1",
            warmup,
            iterations,
            async _ =>
            {
                Paginated<SearchHit<TaskItem>> page = await baseQuery.PaginateSearchAsync(
                    static t => t.SearchVector,
                    static t => t.Title + " — " + t.Notes,
                    static t => new TaskItem(t.Id, t.Title, t.Notes, t.Done, t.CreatedAt, t.OwnerId),
                    static t => t.Id,
                    selectiveQuery,
                    pageQuery,
                    cancellationToken: ct);
                Assert.Equal(_perPage, page.Items.Count);
            });

        var coverDensityResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "fts.gin.rank_cd.page1",
            warmup,
            iterations,
            async _ =>
            {
                Paginated<SearchHit<TaskItem>> page = await baseQuery.PaginateSearchAsync(
                    static t => t.SearchVector,
                    static t => t.Title + " — " + t.Notes,
                    static t => new TaskItem(t.Id, t.Title, t.Notes, t.Done, t.CreatedAt, t.OwnerId),
                    static t => t.Id,
                    coverDensityQuery,
                    pageQuery,
                    rankingOptions: new SearchRankingOptions { UseCoverDensity = true },
                    cancellationToken: ct);
                Assert.Equal(_perPage, page.Items.Count);
            });

        HotPathBenchmarkMetrics.WriteResult(rankedResult);
        HotPathBenchmarkMetrics.WriteResult(coverDensityResult);
    }

    private static PlaygroundDbContext CreateDbContext(string connectionString)
    {
        DbContextOptions<PlaygroundDbContext> options = new DbContextOptionsBuilder<PlaygroundDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new PlaygroundDbContext(options);
    }
}
