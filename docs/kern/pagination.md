# Pagination & Query Helpers

Kern provides consistent offset (`Paginated<T>`) and keyset/cursor (`CursorPage<T>`) pagination across EF Core, in-memory fakes, Inertia v3 (with generated TypeScript definitions), and zero-JavaScript Blazor SSR.

## Core models (`Kern.Core.Pagination`)

- `Paginated<T>` — `items`, `page`, `perPage`, `total`, `totalPages`, `hasNext`, `hasPrevious` (with `Paginated.Create(...)` and `.Map(...)`).
- `CursorPage<T>` — `items`, `perPage`, `nextCursor`, `prevCursor`, `hasMore` (with `CursorPage.Create(...)` and `.Map(...)`).
- `SortDirection` — `Ascending` or `Descending`.

Both envelopes include a `[JsonConstructor]` over all serialized fields so round-tripping works under strict `JsonUnmappedMemberHandling.Disallow`.

## Registering cursor protection

Register `IKernCursorCodec` (backed by ASP.NET Core `IDataProtectionProvider`) in `Bootstrap/AppOptions.cs`:

```csharp
options.ConfigureServices = services =>
{
    services.AddKernPagination();
};
```

Multi-node deployments share the configured Data Protection key ring (for example via `Kern.Auth`'s PostgreSQL key ring) so cursors minted on one web node validate on every other node.

## Strict query-string parsing

Use `PaginationQueryParser.ParsePage` and `PaginationQueryParser.ParseCursor` with an explicit `PaginationQueryOptions` allowlist (Rule 11):

```csharp
PaginationQueryOptions options = new()
{
    DefaultPerPage = 10,
    MaxPerPage = 50,
    DefaultSort = "id",
    AllowedSortFields = ["id", "title", "createdAt", "done"],
    AllowedExtraParameters = ["mode"],
};

PaginationParseResult<PageQuery> result = PaginationQueryParser.ParsePage(httpContext.Request.Query, options);
if (!result.IsValid)
{
    return result.ToProblemResult(); // HTTP 400 ValidationProblemDetails
}
```

The parser collects all errors at once and rejects:

- negative, zero, blank, non-integer, or oversized `page` / `perPage`
- unknown or blank `sort` fields (or any `sort` when `AllowedSortFields` is empty)
- invalid `dir` values (only `asc` / `desc` are accepted)
- blank, oversized, non-base64url, tampered, wrong-purpose, or sort/direction-mismatched `cursor` tokens
- duplicate query parameters (e.g. `?page=1&page=2`)
- conflicting mode parameters (`?page=2&cursor=...`)
- unknown extra query parameters (unless explicitly allowlisted)

## EF Core & in-memory extensions

Offset pagination directly over `IQueryable<T>` (`Kern.Data.Pagination`):

```csharp
Paginated<TaskItem> page = await dbContext.Tasks
    .AsNoTracking()
    .OrderBy(static t => t.Id)
    .Select(static t => new TaskItem(t.Id, t.Title, t.Notes, t.Done, t.CreatedAt))
    .PaginateAsync(query, cancellationToken);
```

Keyset/cursor pagination directly over `IQueryable<T>` with parameterized SQL predicates and deterministic `(sort, id)` tie-breaking:

```csharp
if (!KernCursorKeyConverter.TryValidateCursor(
    cursorCodec,
    query.Cursor,
    "myapp.tasks.v1",
    sortName: "createdAt",
    query.Direction,
    out _,
    out string? error))
{
    return TypedResults.ValidationProblem(new Dictionary<string, string[]>
    {
        ["cursor"] = [error ?? "Cursor is invalid or has been tampered with."],
    });
}

CursorPage<TaskEntity> page = await dbContext.Tasks
    .AsNoTracking()
    .CursorPaginateAsync(
        query,
        sortName: "createdAt",
        static t => t.CreatedAt,
        static t => t.Id,
        cursorCodec,
        "myapp.tasks.v1",
        cancellationToken);
```

For in-memory fakes and unit tests, `KernEnumerablePaginationExtensions` provides matching `Paginate` and `CursorPaginate` methods over `IEnumerable<T>`. Note that string keyset comparisons in EF Core follow the PostgreSQL database collation, while the in-memory helper uses ordinal comparison.

## TypeScript generation (`Kern.Generators`)

When any `[KernProps]` record references `Paginated<T>` or `CursorPage<T>`, `KernPropsTypeScriptGenerator` emits reusable generic TypeScript interfaces:

```ts
export interface Paginated<T> {
  readonly items: readonly T[];
  readonly page: number;
  readonly perPage: number;
  readonly total: number;
  readonly totalPages: number;
  readonly hasNext: boolean;
  readonly hasPrevious: boolean;
}

export interface CursorPage<T> {
  readonly items: readonly T[];
  readonly perPage: number;
  readonly nextCursor: string | null;
  readonly prevCursor: string | null;
  readonly hasMore: boolean;
}
```

Unsupported inner types (such as `Paginated<object>`) still fail compilation with `KERN001`.

## Blazor SSR pager (`KernPager`)

`KernPager` is a zero-JavaScript Blazor SSR component in `Kern.Core.Pagination` built with Rule 16 `/vendor/kern-ui/kern-ui.css` tokens, semantic `<nav aria-label="Pagination">`, `aria-current="page"`, disabled `aria-disabled="true"` controls, 40px touch targets, and light/dark responsive styles.

```razor
<KernPager Page="@TasksPage.Page"
           TotalPages="@TasksPage.TotalPages"
           Total="@TasksPage.Total"
           PerPage="@TasksPage.PerPage"
           ShownCount="@TasksPage.Items.Count"
           HasPrevious="@TasksPage.HasPrevious"
           HasNext="@TasksPage.HasNext"
           PreviousHref="@(TasksPage.HasPrevious ? BuildPageUrl(TasksPage.Page - 1) : null)"
           NextHref="@(TasksPage.HasNext ? BuildPageUrl(TasksPage.Page + 1) : null)"
           PageHref="@BuildPageUrl" />
```

Pass `IsCursor="true"` with `PreviousHref`/`NextHref` for cursor-based SSR lists.

## Security & privacy (Rule 14)

- Cursors are encrypted and authenticated via ASP.NET Core Data Protection with explicit root and endpoint purpose strings, preventing key enumeration, tampering, and cross-endpoint replay.
- Decode failures return generic safe messages without echoing raw cursors, database keys, or cryptographic exception details.
- Playground's live reference endpoints exercise both modes on `/ssr`, `/tasks`, and `GET /api/tasks` (when pagination query params are supplied; bare `GET /api/tasks` preserves the plain array shape).
