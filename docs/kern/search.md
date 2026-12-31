# PostgreSQL Full-Text Search

Kern provides strict full-text search parsing, safe headline highlighting, EF Core + Npgsql `tsvector`/GIN helpers, `Kern.Generators` TypeScript types, and an in-memory parity helper for tests and local fakes — with zero new NuGet or npm packages.

## Core models & safe headlines (`Kern.Core.Search`)

- `SearchQuery(string Query, string Config = "english")` — validated search text and allowlisted PostgreSQL text search configuration identifier.
- `PagedSearchQuery(SearchQuery Search, PageQuery Page)` — search query composed with offset pagination parameters.
- `SearchHeadlineSegment(string Text, bool IsMatch)` — structured fragment returned inside search hits.
- `SearchHit<T>` — `{ item, rank, headline }` envelope with `[JsonConstructor]` (compatible with strict `JsonUnmappedMemberHandling.Disallow`), `.Map(...)`, and `[KernProps]` TypeScript generation.
- `IKernSearchDriver<TItem>` — reserved driver boundary for plugging in an external search engine later without changing application handlers (Rule 3).

### XSS-safe headline rendering

PostgreSQL's `ts_headline` does not HTML-escape source document text. Kern wraps matched lexemes in internal sentinel delimiters (`SearchHeadline.DefaultStartDelimiter` / `SearchHeadline.DefaultStopDelimiter`), strips any literal sentinel occurrences from the document expression before `ts_headline` runs, and parses output into `SearchHeadlineSegment[]`:

- In **React / Inertia**, render `<mark>{segment.text}</mark>` for `isMatch` segments and plain text otherwise — never `dangerouslySetInnerHTML`.
- In **Blazor SSR**, render `<mark>@segment.Text</mark>` for `IsMatch` segments and `@segment.Text` otherwise — never `MarkupString`.
- For callers that need an HTML string, `SearchHeadline.ToSafeHtml(segments)` HTML-encodes every segment via `WebUtility.HtmlEncode` and emits only `<mark>...</mark>` wrappers.

## Strict query-string parsing

Use `SearchQueryParser.Parse` or `SearchQueryParser.ParsePaged` with an explicit `SearchQueryOptions` allowlist (Rules 11 & 20):

```csharp
SearchParseResult<PagedSearchQuery> parsed = SearchQueryParser.ParsePaged(
    httpContext.Request.Query,
    new SearchQueryOptions
    {
        DefaultConfig = SearchDefaults.DefaultConfig,
        AllowedConfigs = SearchDefaults.DefaultAllowedConfigs,
        MaxQueryLength = SearchDefaults.DefaultMaxQueryLength,
        Pagination = new PaginationQueryOptions
        {
            DefaultPerPage = 10,
            MaxPerPage = 50,
            DefaultSort = SearchDefaults.SortRank,
            DefaultDirection = SortDirection.Descending,
            AllowedSortFields = [SearchDefaults.SortRank],
        },
    });

if (!parsed.IsValid || parsed.Value is null)
{
    return parsed.ToProblemResult(); // HTTP 400 ValidationProblemDetails
}
```

The parser collects all errors at once and rejects:

- missing or blank `q` (when `RequireQuery` is `true`, the default)
- queries exceeding `MaxQueryLength` (default 200 characters)
- control characters in `q`, `lang`, or `config`
- unknown or blank `lang` / `config` values (must be lowercase PostgreSQL identifiers in `AllowedConfigs`)
- conflicting `lang` and `config` parameters sent together
- duplicate query parameters
- unknown query parameters (unless explicitly allowlisted)
- invalid pagination parameters (e.g., negative `page`, oversized `perPage`, unknown `sort`, or `cursor`)

## EF Core & PostgreSQL (`Kern.Data.Search`)

### Generated `tsvector` column and GIN index

Add an `NpgsqlTsVector` property to your entity and configure it in `OnModelCreating` with `HasKernSearchVector`:

```csharp
public sealed class TaskEntity
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public NpgsqlTsVector SearchVector { get; set; } = null!;
}

// In OnModelCreating:
entity.HasKernSearchVector(
    static task => task.SearchVector,
    static task => new { task.Title, task.Notes },
    SearchDefaults.DefaultConfig,
    "IX_Tasks_SearchVector");
```

`HasKernSearchVector` validates the configuration identifier and calls Npgsql's built-in `HasGeneratedTsVectorColumn` and `HasIndex(...).HasMethod("GIN")`. Because PostgreSQL computes `GENERATED ALWAYS AS (...) STORED` columns automatically, adding the column in an EF Core migration is additive and populates existing rows without downtime.

### Ranked, highlighted, paginated queries

Use `PaginateSearchAsync` directly over `IQueryable<TEntity>` (returning `Paginated<SearchHit<TResult>>` via `Paginated.Create`, counting matching rows without `ORDER BY` or `ts_headline`, and computing headlines only on the current page slice):

```csharp
Paginated<SearchHit<TaskItem>> results = await dbContext.Tasks
    .AsNoTracking()
    .PaginateSearchAsync(
        static task => task.SearchVector,
        static task => task.Title + " — " + task.Notes,
        static task => new TaskItem(task.Id, task.Title, task.Notes, task.Done, task.CreatedAt, task.OwnerId),
        static task => task.Id,
        searchQuery,
        pageQuery,
        rankingOptions: new SearchRankingOptions { UseCoverDensity = false },
        headlineOptions: new SearchHeadlineOptions { MaxWords = 24, MinWords = 8, MaxFragments = 2 },
        cancellationToken: cancellationToken);
```

All search inputs pass through parameterized `EF.Functions.WebSearchToTsQuery(config, query)` calls, supporting natural websearch syntax (`"exact phrase"`, `OR`, `-negation`) safely without raw SQL concatenation or `to_tsquery` syntax errors.

Use `WhereFullTextMatches` directly when composing custom filtering or non-rank sorting with `PaginateAsync`.

## TypeScript generation (`Kern.Generators`)

Any `[KernProps]` record referencing `SearchHit<T>` or `Paginated<SearchHit<T>>` automatically emits strict generic interfaces with zero `any`:

```ts
export interface SearchHeadlineSegment {
  readonly text: string;
  readonly isMatch: boolean;
}

export interface SearchHit<T> {
  readonly item: T;
  readonly rank: number;
  readonly headline: readonly SearchHeadlineSegment[];
}
```

Unsupported inner types inside `SearchHit<T>` (such as `SearchHit<object>` or `Paginated<SearchHit<Sometimes<int>>>`) fail compilation with diagnostic `KERN001`.

## In-memory parity for tests

For unit tests and zero-config local fakes (like `InMemoryTaskRepository` in `samples/Kern.Playground`), use `InMemorySearchExtensions.SearchInMemory` in `Kern.Core.Search`. It supports quoted phrases, `OR`, `-negation`, term-frequency ranking, deterministic tie-breaking, and `SearchHeadlineSegment` generation.

## Playground reference

`samples/Kern.Playground` wires full-text search end-to-end:

- Additive EF Core migration adding `SearchVector` (`tsvector`) and `IX_Tasks_SearchVector` (`GIN`) on `Tasks`
- `GET /api/tasks/search` returning `Paginated<SearchHit<TaskItem>>` (keeping `GET /api/tasks` bare-array compatibility untouched)
- Optional search UX on both `/ssr` (zero-JS Blazor SSR) and `/tasks` (Inertia v3 + React) rendering safe `<mark>` segments
