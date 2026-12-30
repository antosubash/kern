using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core.Pagination;
using Kern.Data.Testing;
using Kern.Playground.Data;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class PaginationPostgresIntegrationTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryAndPostgres_MatchAcrossEmptyExactBoundaryMultiPageAndTieBreaking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            MigrateAsync,
            ct);

        ServiceCollection services = new();
        services.AddKernPagination();
        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        IKernCursorCodec codec = serviceProvider.GetRequiredService<IKernCursorCodec>();

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString);
        PostgresTaskRepository postgresRepo = new(dbContext, timeProvider);
        InMemoryTaskRepository inMemoryRepo = new(timeProvider);

        // Empty table check (PostgreSQL and enumerable parity).
        Paginated<TaskItem> pgEmpty = await postgresRepo.GetPageAsync(new PageQuery(1, 5, "id", SortDirection.Ascending), ct);
        Paginated<TaskItem> memEmpty = Array.Empty<TaskItem>().Paginate(new PageQuery(1, 5, "id", SortDirection.Ascending));
        Assert.Empty(pgEmpty.Items);
        Assert.Equal(0, pgEmpty.Total);
        Assert.Equal(0, pgEmpty.TotalPages);
        Assert.Equal(memEmpty.TotalPages, pgEmpty.TotalPages);

        CursorPage<TaskItem> pgCursorEmpty = await postgresRepo.GetCursorPageAsync(new CursorQuery(null, 5, "id", SortDirection.Ascending), codec, ct);
        Assert.Empty(pgCursorEmpty.Items);
        Assert.False(pgCursorEmpty.HasMore);
        Assert.Null(pgCursorEmpty.NextCursor);
        Assert.Null(pgCursorEmpty.PrevCursor);

        // Mirror InMemoryTaskRepository's seeded rows into Postgres so both datasets match identically.
        IReadOnlyList<TaskItem> seeded = await inMemoryRepo.GetAllAsync(ct);
        foreach (TaskItem item in seeded)
        {
            dbContext.Tasks.Add(new TaskEntity
            {
                Title = item.Title,
                Notes = item.Notes,
                Done = item.Done,
                CreatedAt = item.CreatedAt,
            });
        }

        await dbContext.SaveChangesAsync(ct);

        // Add 6 more rows with intentional ties on CreatedAt, Title, and Done.
        (string Title, bool Done, TimeSpan Offset)[] extraRows =
        [
            ("Alpha", false, TimeSpan.Zero),
            ("Alpha", true, TimeSpan.Zero),
            ("Bravo", false, TimeSpan.Zero),
            ("Charlie", true, TimeSpan.FromMinutes(10)),
            ("Bravo", true, TimeSpan.FromMinutes(10)),
            ("Delta", false, TimeSpan.FromMinutes(20)),
        ];

        foreach ((string title, bool done, TimeSpan offset) in extraRows)
        {
            timeProvider.SetUtcNow(_fixedNow.Add(offset));
            TaskItem pgTask = await postgresRepo.AddAsync(title, "notes", ct);
            TaskItem memTask = await inMemoryRepo.AddAsync(title, "notes", ct);
            if (done)
            {
                await postgresRepo.ToggleAsync(pgTask.Id, ct);
                await inMemoryRepo.ToggleAsync(memTask.Id, ct);
            }
        }

        int totalRows = seeded.Count + extraRows.Length; // 9 rows

        // Exact boundary (perPage = 9 -> 1 page, no next/prev).
        Paginated<TaskItem> exact = await postgresRepo.GetPageAsync(new PageQuery(1, totalRows, "id", SortDirection.Ascending), ct);
        Assert.Equal(totalRows, exact.Items.Count);
        Assert.Equal(1, exact.TotalPages);
        Assert.False(exact.HasNext);
        Assert.False(exact.HasPrevious);

        // Page beyond end returns empty without throwing.
        Paginated<TaskItem> beyond = await postgresRepo.GetPageAsync(new PageQuery(10, 3, "id", SortDirection.Ascending), ct);
        Assert.Empty(beyond.Items);
        Assert.Equal(totalRows, beyond.Total);
        Assert.Equal(3, beyond.TotalPages);
        Assert.True(beyond.HasPrevious);
        Assert.False(beyond.HasNext);

        // Verify offset & cursor parity across all sort columns and directions.
        string[] sorts = [TaskPagination.SortId, TaskPagination.SortTitle, TaskPagination.SortCreatedAt, TaskPagination.SortDone];
        SortDirection[] dirs = [SortDirection.Ascending, SortDirection.Descending];

        foreach (string sort in sorts)
        {
            foreach (SortDirection dir in dirs)
            {
                Paginated<TaskItem> pgPage1 = await postgresRepo.GetPageAsync(new PageQuery(1, 3, sort, dir), ct);
                Paginated<TaskItem> pgPage2 = await postgresRepo.GetPageAsync(new PageQuery(2, 3, sort, dir), ct);
                Paginated<TaskItem> pgPage3 = await postgresRepo.GetPageAsync(new PageQuery(3, 3, sort, dir), ct);

                Paginated<TaskItem> memPage1 = await inMemoryRepo.GetPageAsync(new PageQuery(1, 3, sort, dir), ct);
                Paginated<TaskItem> memPage2 = await inMemoryRepo.GetPageAsync(new PageQuery(2, 3, sort, dir), ct);
                Paginated<TaskItem> memPage3 = await inMemoryRepo.GetPageAsync(new PageQuery(3, 3, sort, dir), ct);

                Assert.Equal(memPage1.Items.Select(static t => t.Title), pgPage1.Items.Select(static t => t.Title));
                Assert.Equal(memPage2.Items.Select(static t => t.Title), pgPage2.Items.Select(static t => t.Title));
                Assert.Equal(memPage3.Items.Select(static t => t.Title), pgPage3.Items.Select(static t => t.Title));

                // Walk forward with cursor and ensure exact same IDs as offset pages.
                CursorPage<TaskItem> c1 = await postgresRepo.GetCursorPageAsync(new CursorQuery(null, 3, sort, dir), codec, ct);
                Assert.Equal(pgPage1.Items.Select(static t => t.Id), c1.Items.Select(static t => t.Id));
                Assert.True(c1.HasMore);
                Assert.Null(c1.PrevCursor);
                Assert.NotNull(c1.NextCursor);

                CursorPage<TaskItem> c2 = await postgresRepo.GetCursorPageAsync(new CursorQuery(c1.NextCursor, 3, sort, dir), codec, ct);
                Assert.Equal(pgPage2.Items.Select(static t => t.Id), c2.Items.Select(static t => t.Id));
                Assert.True(c2.HasMore);
                Assert.NotNull(c2.PrevCursor);
                Assert.NotNull(c2.NextCursor);

                CursorPage<TaskItem> c3 = await postgresRepo.GetCursorPageAsync(new CursorQuery(c2.NextCursor, 3, sort, dir), codec, ct);
                Assert.Equal(pgPage3.Items.Select(static t => t.Id), c3.Items.Select(static t => t.Id));
                Assert.False(c3.HasMore);
                Assert.Null(c3.NextCursor);
                Assert.NotNull(c3.PrevCursor);

                // Walk backward c3 -> c2 -> c1.
                CursorPage<TaskItem> back2 = await postgresRepo.GetCursorPageAsync(new CursorQuery(c3.PrevCursor, 3, sort, dir), codec, ct);
                Assert.Equal(pgPage2.Items.Select(static t => t.Id), back2.Items.Select(static t => t.Id));
                Assert.NotNull(back2.PrevCursor);
                Assert.NotNull(back2.NextCursor);

                CursorPage<TaskItem> back1 = await postgresRepo.GetCursorPageAsync(new CursorQuery(back2.PrevCursor, 3, sort, dir), codec, ct);
                Assert.Equal(pgPage1.Items.Select(static t => t.Id), back1.Items.Select(static t => t.Id));
                Assert.Null(back1.PrevCursor);
                Assert.True(back1.HasMore);
                Assert.NotNull(back1.NextCursor);
            }
        }
    }

    [Fact]
    public async Task PlaygroundHttpEndpoints_SupportPaginationAndRejectBadInputsWith400()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        // Bare GET /api/tasks preserves backward-compatible JSON array.
        using HttpResponseMessage bareResp = await client.GetAsync(new Uri("/api/tasks", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, bareResp.StatusCode);
        TaskItem[]? bareTasks = await bareResp.Content.ReadFromJsonAsync<TaskItem[]>(ct);
        Assert.NotNull(bareTasks);
        Assert.True(bareTasks.Length >= 3);

        // Offset pagination on /api/tasks.
        using HttpResponseMessage pageResp = await client.GetAsync(new Uri("/api/tasks?page=1&perPage=2&sort=id&dir=asc", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
        Paginated<TaskItem>? page = await pageResp.Content.ReadFromJsonAsync<Paginated<TaskItem>>(ct);
        Assert.NotNull(page);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(1, page.Page);
        Assert.True(page.HasNext);
        Assert.False(page.HasPrevious);

        // Cursor pagination on /api/tasks.
        using HttpResponseMessage c1Resp = await client.GetAsync(new Uri("/api/tasks?mode=cursor&perPage=2&sort=id&dir=asc", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, c1Resp.StatusCode);
        CursorPage<TaskItem>? c1 = await c1Resp.Content.ReadFromJsonAsync<CursorPage<TaskItem>>(ct);
        Assert.NotNull(c1);
        Assert.Equal(2, c1.Items.Count);
        Assert.True(c1.HasMore);
        Assert.NotNull(c1.NextCursor);

        using HttpResponseMessage c2Resp = await client.GetAsync(new Uri($"/api/tasks?mode=cursor&cursor={Uri.EscapeDataString(c1.NextCursor)}&perPage=2&sort=id&dir=asc", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, c2Resp.StatusCode);
        CursorPage<TaskItem>? c2 = await c2Resp.Content.ReadFromJsonAsync<CursorPage<TaskItem>>(ct);
        Assert.NotNull(c2);
        Assert.NotEmpty(c2.Items);
        Assert.NotNull(c2.PrevCursor);

        // Bad inputs must return 400 ValidationProblemDetails across /api/tasks, /tasks, and /ssr.
        string[] badQueries =
        [
            "?page=-1",
            "?page=0",
            "?page=abc",
            "?perPage=999",
            "?sort=unknown",
            "?dir=sideways",
            "?mode=invalid",
            "?page=1&cursor=abc",
            "?foo=bar",
            "?cursor=tamperedToken",
        ];

        string[] routes = ["/api/tasks", "/tasks", "/ssr"];
        foreach (string route in routes)
        {
            foreach (string query in badQueries)
            {
                using HttpResponseMessage badResp = await client.GetAsync(new Uri($"{route}{query}", UriKind.Relative), ct);
                Assert.True(
                    badResp.StatusCode == HttpStatusCode.BadRequest,
                    $"Expected 400 for {route}{query}, got {(int)badResp.StatusCode}");
                string body = await badResp.Content.ReadAsStringAsync(ct);
                using JsonDocument doc = JsonDocument.Parse(body);
                Assert.True(doc.RootElement.TryGetProperty("errors", out _));
            }
        }

        // SSR cursor mode renders zero scripts and KernPager markup.
        using HttpResponseMessage ssrCursorResp = await client.GetAsync(new Uri("/ssr?mode=cursor&perPage=2", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, ssrCursorResp.StatusCode);
        string ssrHtml = await ssrCursorResp.Content.ReadAsStringAsync(ct);
        Assert.Contains("kern-pager", ssrHtml, StringComparison.Ordinal);
        Assert.Contains("cursor mode", ssrHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", ssrHtml, StringComparison.OrdinalIgnoreCase);

        // Out-of-range offset page clamps Previous link to the last existing page.
        using HttpResponseMessage ssrBeyondResp = await client.GetAsync(new Uri("/ssr?mode=offset&page=99&perPage=2", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, ssrBeyondResp.StatusCode);
        string ssrBeyondHtml = await ssrBeyondResp.Content.ReadAsStringAsync(ct);
        Assert.Contains("page=2", ssrBeyondHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("page=98", ssrBeyondHtml, StringComparison.Ordinal);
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
}
