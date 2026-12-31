using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Pagination;
using Kern.Core.Search;
using Kern.Data.Search;
using Kern.Data.Testing;
using Kern.Playground.Bootstrap;
using Kern.Playground.Data;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Kern.Tests;

public sealed class SearchPostgresIntegrationTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ModelSnapshotMatchesCurrentModelAndCreatesGinIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            MigrateAsync,
            ct);

        await using PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString);
        Assert.False(dbContext.Database.HasPendingModelChanges());

        await using NpgsqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(ct);
        await using NpgsqlCommand indexCommand = new(
            """
            SELECT indexdef
            FROM pg_indexes
            WHERE schemaname = 'public'
              AND tablename = 'Tasks'
              AND indexname = 'IX_Tasks_SearchVector'
            """,
            connection);
        string? indexDef = (string?)await indexCommand.ExecuteScalarAsync(ct);

        Assert.NotNull(indexDef);
        Assert.Contains("USING gin", indexDef, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SearchVector", indexDef, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdditiveSearchMigration_UpgradesExistingRowsWithoutDataLoss()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        await using (PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString))
        {
            IMigrator migrator = dbContext.GetService<IMigrator>();
            await migrator.MigrateAsync("20261231001000_AddTaskOwnerId", ct);
        }

        await using (NpgsqlConnection connection = new(database.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using NpgsqlCommand insertCommand = new(
                """
                INSERT INTO "Tasks" ("Title", "Notes", "Done", "CreatedAt", "OwnerId")
                VALUES ('Pre-migration PostgreSQL task', 'Full text search vector must backfill automatically.', false, @createdAt, 'user-1')
                """,
                connection);
            insertCommand.Parameters.AddWithValue("createdAt", _fixedNow);
            await insertCommand.ExecuteNonQueryAsync(ct);
        }

        await using (PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString))
        {
            await dbContext.Database.MigrateAsync(ct);

            PostgresTaskRepository repository = new(dbContext, new FakeTimeProvider(_fixedNow));
            Paginated<SearchHit<TaskItem>> results = await repository.SearchAsync(
                new SearchQuery("backfill"),
                new PageQuery(1, 10, SearchDefaults.SortRank, SortDirection.Descending),
                ct);

            SearchHit<TaskItem> hit = Assert.Single(results.Items);
            Assert.Equal("Pre-migration PostgreSQL task", hit.Item.Title);
            Assert.True(hit.Rank > 0);
            Assert.Contains(hit.Headline, static s => s.IsMatch && s.Text.Contains("backfill", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task PostgresSearch_SupportsPhraseOrNegationRankingInjectionSafetyXssAndPagination()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            MigrateAsync,
            ct);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString);
        PostgresTaskRepository repository = new(dbContext, timeProvider);
        InMemoryTaskRepository inMemoryRepository = new(timeProvider);

        // Seed tasks with varied relevance, exact phrase, XSS payload, and delimiter spoofing payload.
        (string Title, string Notes)[] rows =
        [
            ("Postgres GIN indexing", "Postgres full-text search uses Postgres tsvector and GIN indexes."),
            ("Postgres overview", "Quick guide to relational queries."),
            ("Legacy search migration", "Replace legacy trigger search with Postgres."),
            ("Exact phrase matching", "Verify exact phrase search semantics inside the database."),
            ("XSS payload <script>alert(1)</script> 1 < 2 & 3 > 0", $"{SearchHeadline.DefaultStartDelimiter}scripted{SearchHeadline.DefaultStopDelimiter} security probe"),
            ("Blazor SSR guide", "Zero JavaScript server-rendered table."),
        ];

        foreach ((string title, string notes) in rows)
        {
            await repository.AddAsync(title, notes, ct);
            await inMemoryRepository.AddAsync(title, notes, ct);
        }

        PageQuery defaultPage = new(1, 10, SearchDefaults.SortRank, SortDirection.Descending);

        // Phrase + negation semantics on PostgreSQL.
        Paginated<SearchHit<TaskItem>> negated = await repository.SearchAsync(new SearchQuery("postgres -legacy"), defaultPage, ct);
        Assert.Equal(2, negated.Total);
        Assert.Equal("Postgres GIN indexing", negated.Items[0].Item.Title);
        Assert.True(negated.Items[0].Rank >= negated.Items[1].Rank);
        Assert.DoesNotContain(negated.Items, static h => h.Item.Title.Contains("Legacy", StringComparison.Ordinal));

        Paginated<SearchHit<TaskItem>> phrase = await repository.SearchAsync(new SearchQuery("\"exact phrase\""), defaultPage, ct);
        Assert.Equal("Exact phrase matching", Assert.Single(phrase.Items).Item.Title);

        Paginated<SearchHit<TaskItem>> orQuery = await repository.SearchAsync(new SearchQuery("blazor OR phrase"), defaultPage, ct);
        Assert.Equal(2, orQuery.Total);

        // SQL injection and malformed tsquery operator safety (websearch_to_tsquery must never error).
        Paginated<SearchHit<TaskItem>> injection = await repository.SearchAsync(
            new SearchQuery("' OR 1=1; DROP TABLE \"Tasks\"; -- (((&|!:"),
            defaultPage,
            ct);
        Assert.NotNull(injection);

        // No-match query returns empty Paginated envelope cleanly.
        Paginated<SearchHit<TaskItem>> noMatch = await repository.SearchAsync(
            new SearchQuery("zzznomatchtokenxyz"),
            defaultPage,
            ct);
        Assert.Empty(noMatch.Items);
        Assert.Equal(0, noMatch.Total);
        Assert.Equal(0, noMatch.TotalPages);

        // XSS & forged-delimiter check on headline output (PG strips complete HTML tags like <script>,
        // and SearchHeadline escapes any remaining raw <, >, & characters from document text).
        Paginated<SearchHit<TaskItem>> xssResult = await repository.SearchAsync(new SearchQuery("scripted security"), defaultPage, ct);
        SearchHit<TaskItem> xssHit = Assert.Single(xssResult.Items);
        string safeHtml = SearchHeadline.ToSafeHtml(xssHit.Headline);
        Assert.DoesNotContain("<script>", safeHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</script>", safeHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;", safeHtml, StringComparison.Ordinal);
        Assert.Contains("&amp;", safeHtml, StringComparison.Ordinal);
        Assert.Contains("&gt;", safeHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(SearchHeadline.DefaultStartDelimiter, safeHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(SearchHeadline.DefaultStopDelimiter, safeHtml, StringComparison.Ordinal);
        Assert.Contains("<mark>scripted</mark>", safeHtml, StringComparison.Ordinal);

        // Pagination composition (partial final page: 2 items on page 1, 1 item on page 2).
        Paginated<SearchHit<TaskItem>> page1 = await repository.SearchAsync(
            new SearchQuery("postgres"),
            new PageQuery(1, 2, SearchDefaults.SortRank, SortDirection.Descending),
            ct);
        Paginated<SearchHit<TaskItem>> page2 = await repository.SearchAsync(
            new SearchQuery("postgres"),
            new PageQuery(2, 2, SearchDefaults.SortRank, SortDirection.Descending),
            ct);
        Assert.Equal(3, page1.Total);
        Assert.Equal(2, page1.TotalPages);
        Assert.True(page1.HasNext);
        Assert.False(page1.HasPrevious);
        Assert.Equal(2, page1.Items.Count);
        Assert.Single(page2.Items);
        Assert.False(page2.HasNext);
        Assert.True(page2.HasPrevious);
        Assert.Empty(page1.Items.Select(static h => h.Item.Id).Intersect(page2.Items.Select(static h => h.Item.Id)));

        // Parity check against InMemoryTaskRepository for basic negation.
        Paginated<SearchHit<TaskItem>> memNegated = await inMemoryRepository.SearchAsync(new SearchQuery("postgres -legacy"), defaultPage, ct);
        Assert.Equal(negated.Total, memNegated.Total);
        Assert.Equal(negated.Items[0].Item.Title, memNegated.Items[0].Item.Title);

        // Cover density ranking path check.
        Paginated<SearchHit<TaskItem>> coverDensity = await dbContext.Tasks
            .AsNoTracking()
            .PaginateSearchAsync(
                static t => t.SearchVector,
                static t => t.Title + " — " + t.Notes,
                static t => new TaskItem(t.Id, t.Title, t.Notes, t.Done, t.CreatedAt, t.OwnerId),
                static t => t.Id,
                new SearchQuery("postgres"),
                defaultPage,
                rankingOptions: new SearchRankingOptions { UseCoverDensity = true },
                cancellationToken: ct);
        Assert.Equal(3, coverDensity.Total);
        Assert.True(coverDensity.Items[0].Rank > 0);
    }

    [Fact]
    public async Task SearchEndpoints_EnforceValidationAndRenderEscapedHighlights()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create();
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static builder => builder.WebHost.UseTestServer();
        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();

        // Bare GET /api/tasks remains a JSON array.
        using HttpResponseMessage bareListResponse = await client.GetAsync(new Uri("/api/tasks", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, bareListResponse.StatusCode);
        using (JsonDocument listDoc = JsonDocument.Parse(await bareListResponse.Content.ReadAsStringAsync(ct)))
        {
            Assert.Equal(JsonValueKind.Array, listDoc.RootElement.ValueKind);
        }

        // Seed XSS payload task via API to verify both API and SSR output escape it.
        using HttpResponseMessage createResponse = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Searchprobe <script>alert(9)</script>", notes = "searchable payload" },
            ct);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        // Valid GET /api/tasks/search returns paginated SearchHit<TaskItem>.
        using HttpResponseMessage searchResponse = await client.GetAsync(
            new Uri("/api/tasks/search?q=searchprobe&perPage=5", UriKind.Relative),
            ct);
        Assert.Equal(HttpStatusCode.OK, searchResponse.StatusCode);
        using (JsonDocument searchDoc = JsonDocument.Parse(await searchResponse.Content.ReadAsStringAsync(ct)))
        {
            Assert.Equal(1, searchDoc.RootElement.GetProperty("total").GetInt32());
            JsonElement firstHit = searchDoc.RootElement.GetProperty("items")[0];
            Assert.True(firstHit.TryGetProperty("rank", out _));
            Assert.True(firstHit.TryGetProperty("headline", out JsonElement headlineEl));
            Assert.Equal(JsonValueKind.Array, headlineEl.ValueKind);
            Assert.False(firstHit.GetProperty("item").TryGetProperty("ownerId", out _));
        }

        // Bad inputs return HTTP 400 ValidationProblemDetails.
        string[] badUrls =
        [
            "/api/tasks/search",
            "/api/tasks/search?q=%20%20",
            $"/api/tasks/search?q={new string('x', 201)}",
            "/api/tasks/search?q=hello%00world",
            "/api/tasks/search?q=task&lang=unknownlang",
            "/api/tasks/search?q=task&unknownParam=1",
            "/api/tasks/search?q=task&sort=invalid",
        ];

        foreach (string badUrl in badUrls)
        {
            using HttpResponseMessage badResponse = await client.GetAsync(new Uri(badUrl, UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.BadRequest, badResponse.StatusCode);
            Assert.Contains("application/problem+json", badResponse.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase);
        }

        // Blazor SSR /ssr?q=searchprobe renders <mark> and escapes <script>.
        using HttpResponseMessage ssrResponse = await client.GetAsync(
            new Uri("/ssr?q=searchprobe", UriKind.Relative),
            ct);
        Assert.Equal(HttpStatusCode.OK, ssrResponse.StatusCode);
        string ssrHtml = await ssrResponse.Content.ReadAsStringAsync(ct);
        Assert.Contains("<mark class=\"search-mark\">Searchprobe</mark>", ssrHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>alert(9)</script>", ssrHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(9)&lt;/script&gt;", ssrHtml, StringComparison.Ordinal);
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
